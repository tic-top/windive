#include "SkydiveCore.h"
#include "../Probes/GpuProbe.cpp"
#include "../Probes/WindowCard.h"
#include <wtsapi32.h>
#undef HR
#define HR(call) check((call), __LINE__, "videoHr")
#include "TailEncoder.h"
#include <shellscalingapi.h>
#include <atomic>
#include <cerrno>
#include <climits>
#include <cmath>
#include <cstring>
#include <cwchar>
#include <memory>
#include <string>

#pragma comment(lib,"gdi32.lib")
#pragma comment(lib,"shcore.lib")

// 'H' while the agent drives the system pointer, 'S' after: macOS hides the system pointer then
//, so the captured cursor leaves the video and only the model arrow shows.
// The composited arrow (composite mode) is drawn regardless, as the macOS compositor.
bool cursorHidden = false;
bool cursorCaptured() { return captureCursor && !cursorHidden; }

struct VideoTarget {
    bool pattern = false, single = false, blue = false, selected = false;
    // composite: draw one arrow at the system pointer (WGC cursor off), as macOS compositeCursor.
    bool composite = false;
    RECT bounds{};
    const wchar_t* name = L"";
    HMONITOR monitor = nullptr;
    // Thumbnails of every display (core layout), strip 0 = the active display alone.
    LONG strip = 0;
    int activeIndex = -1;
    std::vector<RECT> displays;

    void verify() const {
        if (!monitor) return;
        MONITORINFOEXW info{};
        info.cbSize = sizeof(info);
        if (!GetMonitorInfoW(monitor, &info) || !EqualRect(&bounds, &info.rcMonitor) ||
            (*name ? _wcsicmp(info.szDevice, name) != 0 : !(info.dwFlags & MONITORINFOF_PRIMARY)))
            videoSizeFailure("monitorVerify", __LINE__, bounds.right - bounds.left, bounds.bottom - bounds.top,
                             info.rcMonitor.right - info.rcMonitor.left, info.rcMonitor.bottom - info.rcMonitor.top);
    }

    void select() {
        if (pattern) return;
        monitor = MonitorFromPoint({bounds.left, bounds.top}, MONITOR_DEFAULTTONULL);
        if (!monitor) videoFailure(E_INVALIDARG, "monitorSelect", __LINE__);
        if (!selected) {
            MONITORINFO info{sizeof(info)};
            if (!GetMonitorInfoW(monitor, &info)) videoFailure(E_INVALIDARG, "monitorInfo", __LINE__);
            bounds = info.rcMonitor;
        }
        verify();
    }
};

VideoTarget target;

void sendBytes(const void* data, DWORD length) {
    DWORD sent = 0;
    if (!WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), data, length, &sent, nullptr) || sent != length)
        videoFailure(E_ABORT, "pipeWrite", __LINE__);
}

// Header: length, QPC capture time, and with thumbnails the frame's 10-byte SVIEW payload.
void deliverFrame(const BYTE* data, DWORD length, const Slot* slot) {
    target.verify();
    LONGLONG stamp = slot ? slot->captured.QuadPart : 0;
    // Only the opt-in diagnostics reader requests this extension. Old helpers still
    // produce the normal length, and idle markers keep their original layout.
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

SkydiveRect coreRect(const RECT& rect) {
    return {double(rect.left), double(rect.top), double(rect.right - rect.left), double(rect.bottom - rect.top)};
}

HMONITOR monitorAt(const RECT& rect) {
    HMONITOR monitor = MonitorFromPoint({rect.left, rect.top}, MONITOR_DEFAULTTONULL);
    MONITORINFO info{sizeof(info)};
    if (!monitor || !GetMonitorInfoW(monitor, &info) || !EqualRect(&rect, &info.rcMonitor))
        videoSizeFailure("thumbnailMonitor", __LINE__, rect.right - rect.left, rect.bottom - rect.top,
                         info.rcMonitor.right - info.rcMonitor.left, info.rcMonitor.bottom - info.rcMonitor.top);
    return monitor;
}

ComPtr<ID2D1Bitmap> shared(ID2D1RenderTarget* target, ID3D11Texture2D* texture);

struct Scaler {
    ComPtr<ID2D1RenderTarget> surface;
    ComPtr<ID2D1Bitmap> bitmap;
    ComPtr<ID3D11VideoContext> video;
    ComPtr<ID3D11VideoDevice> hardware;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorInputView> in;
    std::map<ID3D11Texture2D*, ComPtr<ID3D11VideoProcessorOutputView>> outputs;
    UINT frame = 0;

    void setup(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* input,
               UINT inputWidth, UINT inputHeight, UINT outputWidth, UINT outputHeight,
               ID2D1RenderTarget* softwareTarget = nullptr) {
        if (softwareTarget) {
            surface = softwareTarget;
            bitmap = shared(softwareTarget, input);
            return;
        }
        HR(device->QueryInterface(IID_PPV_ARGS(&hardware)));
        HR(context->QueryInterface(IID_PPV_ARGS(&video)));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
        content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        content.InputFrameRate = content.OutputFrameRate = {60, 1};
        content.InputWidth = inputWidth;
        content.InputHeight = inputHeight;
        content.OutputWidth = outputWidth;
        content.OutputHeight = outputHeight;
        content.Usage = D3D11_VIDEO_USAGE_OPTIMAL_QUALITY;
        HR(hardware->CreateVideoProcessorEnumerator(&content, &enumerator));
        HR(hardware->CreateVideoProcessor(enumerator.Get(), 0, &processor));
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        HR(hardware->CreateVideoProcessorInputView(input, enumerator.Get(), &view, &in));
        RECT source{0, 0, LONG(inputWidth), LONG(inputHeight)}, destination{0, 0, LONG(outputWidth), LONG(outputHeight)};
        video->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        video->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &source);
        video->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &destination);
    }

    void blit(ID3D11Texture2D* output) {
        if (surface) {
            auto size = surface->GetSize();
            surface->BeginDraw();
            surface->DrawBitmap(bitmap.Get(), D2D1::RectF(0, 0, size.width, size.height));
            HR(surface->EndDraw());
            return;
        }
        auto& view = outputs[output];
        if (!view) {
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc{};
            desc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            HR(hardware->CreateVideoProcessorOutputView(output, enumerator.Get(), &desc, &view));
        }
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = in.Get();
        HR(video->VideoProcessorBlt(processor.Get(), view.Get(), frame++, 1, &stream));
    }
};

ComPtr<ID3D11Texture2D> bgra(ID3D11Device* device, UINT w, UINT h, UINT bind) {
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = w;
    desc.Height = h;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.BindFlags = bind;
    ComPtr<ID3D11Texture2D> texture;
    HR(device->CreateTexture2D(&desc, nullptr, &texture));
    return texture;
}

ComPtr<ID2D1RenderTarget> drawOn(ID2D1Factory* factory, ID3D11Texture2D* texture) {
    ComPtr<IDXGISurface> surface;
    HR(texture->QueryInterface(IID_PPV_ARGS(&surface)));
    auto properties = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_DEFAULT,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
    ComPtr<ID2D1RenderTarget> result;
    HR(factory->CreateDxgiSurfaceRenderTarget(surface.Get(), properties, &result));
    result->SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED);
    return result;
}

ComPtr<ID2D1Bitmap> shared(ID2D1RenderTarget* target, ID3D11Texture2D* texture) {
    ComPtr<IDXGISurface> surface;
    HR(texture->QueryInterface(IID_PPV_ARGS(&surface)));
    auto properties = D2D1::BitmapProperties(D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
    ComPtr<ID2D1Bitmap> bitmap;
    HR(target->CreateSharedBitmap(__uuidof(IDXGISurface), surface.Get(), &properties, &bitmap));
    return bitmap;
}

// A non-active display: its own WGC session, scaled to the tile about once a second (macOS
// refreshes SCK screenshots at tile size every second).
struct Thumbnail {
    RECT bounds{};
    capture::GraphicsCaptureItem item{nullptr};
    WgcCapture frames{2};
    ComPtr<ID3D11Texture2D> native, tile;
    Scaler scale;
    ComPtr<ID2D1Bitmap> bitmap;
    UINT nativeWidth = 0, nativeHeight = 0;
    bool ready = false;
};

// The composed frame: active display scaled to its video size, the composited arrow, the strip of
// thumbnails with the pointer display outlined red, converted to the NV12 slot the encoder takes.
// Layout, SVIEW and arrow placement all come from the shared core.
struct Composer {
    SkydiveDisplayLayout layout{};
    std::vector<SkydiveRect> tiles, displays;
    int active = -1;
    bool arrowEnabled = false, software = false;
    UINT activeWidth = 0, activeHeight = 0, frameWidth = 0, frameHeight = 0;
    SkydiveRect activeBounds{};
    ComPtr<ID2D1Factory> factory;
    ComPtr<ID3D11Texture2D> activeTexture, canvas;
    ComPtr<ID2D1RenderTarget> activeTarget, canvasTarget;
    ComPtr<ID2D1Bitmap> activeBitmap, arrow;
    ComPtr<ID2D1SolidColorBrush> brush;
    D2D1_SIZE_F arrowSize{};
    double hotspotX = 0, hotspotY = 0;
    Scaler scale, convert;
    std::vector<std::unique_ptr<Thumbnail>> thumbnails;
    double refreshed = -1e18;
    int lastPointerTile = -2;

    bool composed() const { return !displays.empty(); }

    void arrange(UINT width, UINT height, const std::vector<RECT>& rects, int index, LONG strip, RECT activeRect) {
        activeWidth = width;
        activeHeight = height;
        activeBounds = coreRect(activeRect);
        frameWidth = width;
        frameHeight = height;
        if (rects.empty()) return;
        for (auto& rect : rects) displays.push_back(coreRect(rect));
        tiles.resize(displays.size());
        active = index;
        if (skydive_display_layout(width, height, displays[index], displays.data(), int32_t(displays.size()), strip,
                                   &layout, tiles.data()) != 0) videoFailure(E_INVALIDARG, "displayLayout", __LINE__);
        frameWidth = UINT(layout.width);
        frameHeight = UINT(layout.height);
    }

    void loadArrow(UINT dpi) {
        int size = GetSystemMetricsForDpi(SM_CXCURSOR, dpi);
        if (size <= 0 || size > 512) videoFailure(E_FAIL, "cursorSize", __LINE__);
        auto cursor = HCURSOR(LoadImageW(nullptr, MAKEINTRESOURCEW(32512), IMAGE_CURSOR, size, size, LR_SHARED));
        if (!cursor) videoFailure(E_FAIL, "cursorLoad", __LINE__);
        ICONINFO info{};
        if (!GetIconInfo(cursor, &info)) videoFailure(E_FAIL, "cursorInfo", __LINE__);
        // The OEM arrow loads only shared, and a shared cursor keeps the size it was first loaded
        // at; DrawIconEx below scales it to `size`, so scale the hotspot the same way.
        BITMAP image{};
        bool measured = GetObjectW(info.hbmColor ? info.hbmColor : info.hbmMask, sizeof(image), &image) != 0;
        if (info.hbmMask) DeleteObject(info.hbmMask);
        if (info.hbmColor) DeleteObject(info.hbmColor);
        double imageWidth = measured && image.bmWidth > 0 ? image.bmWidth : size;
        double imageHeight = measured && image.bmHeight > 0 ? (info.hbmColor ? image.bmHeight : image.bmHeight / 2.0) : size;
        hotspotX = info.xHotspot * size / imageWidth;
        hotspotY = info.yHotspot * size / imageHeight;
        // Draw over black and over white to recover premultiplied colour and coverage.
        std::vector<BYTE> pixels[2];
        HDC screen = GetDC(nullptr);
        HDC memory = CreateCompatibleDC(screen);
        for (int pass = 0; pass < 2; ++pass) {
            BITMAPINFO header{};
            header.bmiHeader.biSize = sizeof(header.bmiHeader);
            header.bmiHeader.biWidth = size;
            header.bmiHeader.biHeight = -size;
            header.bmiHeader.biPlanes = 1;
            header.bmiHeader.biBitCount = 32;
            void* bits = nullptr;
            HBITMAP dib = CreateDIBSection(screen, &header, DIB_RGB_COLORS, &bits, nullptr, 0);
            if (!dib) videoFailure(E_FAIL, "cursorBitmap", __LINE__);
            auto old = SelectObject(memory, dib);
            std::memset(bits, pass ? 0xff : 0, size_t(size) * size * 4);
            DrawIconEx(memory, 0, 0, cursor, size, size, 0, nullptr, DI_NORMAL);
            GdiFlush();
            pixels[pass].assign(static_cast<BYTE*>(bits), static_cast<BYTE*>(bits) + size_t(size) * size * 4);
            SelectObject(memory, old);
            DeleteObject(dib);
        }
        DeleteDC(memory);
        ReleaseDC(nullptr, screen);
        std::vector<BYTE> premultiplied(size_t(size) * size * 4);
        for (size_t index = 0; index < premultiplied.size(); index += 4) {
            int spread = 0;
            for (int channel = 0; channel < 3; ++channel)
                spread += int(pixels[1][index + channel]) - int(pixels[0][index + channel]);
            int alpha = std::clamp(255 - spread / 3, 0, 255);
            for (int channel = 0; channel < 3; ++channel)
                premultiplied[index + channel] = BYTE(std::min<int>(pixels[0][index + channel], alpha));
            premultiplied[index + 3] = BYTE(alpha);
        }
        auto properties = D2D1::BitmapProperties(D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
        HR(activeTarget->CreateBitmap(D2D1::SizeU(size, size), premultiplied.data(), size * 4, properties, &arrow));
        arrowSize = D2D1::SizeF(float(size), float(size));
    }

    // `input` is the native BGRA frame of the active display (Source.input or a synthetic texture).
    void setup(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* input, UINT nativeWidth,
               UINT nativeHeight, UINT dpi, bool drawArrow) {
        arrowEnabled = drawArrow;
        software = !usesVideoProcessor(device);
        HR(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.GetAddressOf()));
        constexpr UINT drawable = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        activeTexture = bgra(device, activeWidth, activeHeight, drawable);
        activeTarget = drawOn(factory.Get(), activeTexture.Get());
        scale.setup(device, context, input, nativeWidth, nativeHeight, activeWidth, activeHeight,
                    software ? activeTarget.Get() : nullptr);
        if (composed()) {
            canvas = bgra(device, frameWidth, frameHeight, drawable);
            canvasTarget = drawOn(factory.Get(), canvas.Get());
            activeBitmap = shared(canvasTarget.Get(), activeTexture.Get());
            HR(canvasTarget->CreateSolidColorBrush(D2D1::ColorF(0, 0, 0), &brush));
            thumbnails.resize(displays.size());
        }
        if (!software) convert.setup(device, context, output(), frameWidth, frameHeight, frameWidth, frameHeight);
        if (drawArrow) loadArrow(dpi);
    }

    ID3D11Texture2D* output() const { return composed() ? canvas.Get() : activeTexture.Get(); }

    void finish(ID3D11DeviceContext* context, Slot& slot) {
        if (software) slot.texture = output();
        else convert.blit(slot.texture.Get());
        context->Flush();
    }

    Thumbnail& thumbnail(ID3D11Device* device, size_t index) {
        auto& entry = thumbnails[index];
        if (!entry) {
            entry = std::make_unique<Thumbnail>();
            auto& tile = tiles[index];
            entry->tile = bgra(device, UINT(tile.width), UINT(tile.height),
                               D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
            entry->bitmap = shared(canvasTarget.Get(), entry->tile.Get());
        }
        return *entry;
    }

    // Live WGC thumbnail of a real monitor; the system cursor follows the active session's mode.
    void watch(ID3D11Device* device, ID3D11DeviceContext* context, size_t index, const RECT& bounds) {
        auto& entry = thumbnail(device, index);
        entry.bounds = bounds;
        auto monitor = monitorAt(bounds);
        auto interop = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        HR(interop->CreateForMonitor(monitor, winrt::guid_of<capture::GraphicsCaptureItem>(), winrt::put_abi(entry.item)));
        entry.nativeWidth = entry.item.Size().Width;
        entry.nativeHeight = entry.item.Size().Height;
        if (LONG(entry.nativeWidth) != bounds.right - bounds.left || LONG(entry.nativeHeight) != bounds.bottom - bounds.top)
            videoSizeFailure("thumbnailSize", __LINE__, bounds.right - bounds.left, bounds.bottom - bounds.top,
                             entry.nativeWidth, entry.nativeHeight);
        entry.native = bgra(device, entry.nativeWidth, entry.nativeHeight,
                            software ? D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE : 0);
        auto surface = software ? drawOn(factory.Get(), entry.tile.Get()) : ComPtr<ID2D1RenderTarget>{};
        entry.scale.setup(device, context, entry.native.Get(), entry.nativeWidth, entry.nativeHeight,
                          UINT(tiles[index].width), UINT(tiles[index].height), surface.Get());
        startCapture(entry.frames, wrapCaptureDevice(device), entry.item, cursorCaptured());
    }

    // Offline probes: a solid-colour thumbnail instead of a capture.
    void paint(ID3D11Device* device, size_t index, D2D1_COLOR_F colour) {
        auto& entry = thumbnail(device, index);
        auto target = drawOn(factory.Get(), entry.tile.Get());
        target->BeginDraw();
        target->Clear(colour);
        HR(target->EndDraw());
        entry.ready = true;
    }

    void captureCursorIn(bool on) {
        for (auto& entry : thumbnails)
            if (entry) entry->frames.setCursor(on);
    }

    bool thumbnailsReady() const {
        for (size_t index = 0; index < thumbnails.size(); ++index)
            if (int(index) != active && thumbnails[index] && !thumbnails[index]->ready) return false;
        return true;
    }

    void refresh(ID3D11DeviceContext* context, double now) {
        if (!composed() || (now - refreshed < 1000 && thumbnailsReady())) return;
        bool all = true;
        for (auto& entry : thumbnails) {
            if (!entry || !entry->item) continue;
            if (monitorAt(entry->bounds) == nullptr) videoFailure(E_INVALIDARG, "thumbnailMissing", __LINE__);
            const bool received = entry->frames.read([&](const auto& frame) {
                const auto size = frame.ContentSize();
                if (size.Width != LONG(entry->nativeWidth) || size.Height != LONG(entry->nativeHeight))
                    videoSizeFailure("thumbnailFrame", __LINE__, entry->nativeWidth, entry->nativeHeight, size.Width, size.Height);
                copyCapture(frame, context, entry->native.Get(), entry->nativeWidth, entry->nativeHeight);
            });
            if (!received) { all = all && entry->ready; continue; }
            entry->scale.blit(entry->tile.Get());
            entry->ready = true;
        }
        if (all) refreshed = now;
    }

    // Composes one frame for `pointer` (global physical pixels) into the slot and its SVIEW payload.
    void render(ID3D11DeviceContext* context, Slot& slot, bool hasPointer, POINT pointer) {
        scale.blit(activeTexture.Get());
        if (arrowEnabled && hasPointer) {
            SkydiveRect rect{};
            if (skydive_cursor_rect(pointer.x, pointer.y, activeBounds, {double(activeWidth), double(activeHeight)},
                                    {arrowSize.width, arrowSize.height}, hotspotX, hotspotY, true, &rect)) {
                activeTarget->BeginDraw();
                activeTarget->DrawBitmap(arrow.Get(), D2D1::RectF(float(rect.x), float(rect.y),
                    float(rect.x + rect.width), float(rect.y + rect.height)), 1, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
                HR(activeTarget->EndDraw());
            }
        }
        std::memset(slot.viewPayload, 0, sizeof(slot.viewPayload));
        if (!composed()) return finish(context, slot);
        SkydiveDisplayView view{};
        int pointerTile = -1;
        if (skydive_display_view(displays.data(), int32_t(displays.size()), active, hasPointer, pointer.x, pointer.y, &view)) {
            bool known = view.cursor > 0;
            skydive_display_view_payload(view.view, known, view.cursor, known, view.x, known, view.y, slot.viewPayload);
            pointerTile = view.cursor - 1;
        }
        lastPointerTile = pointerTile;
        context->CopySubresourceRegion(canvas.Get(), 0, 0, 0, 0, activeTexture.Get(), 0, nullptr);
        canvasTarget->BeginDraw();
        auto strip = layout.bottom ? D2D1::RectF(0, float(activeHeight), float(frameWidth), float(frameHeight))
                                   : D2D1::RectF(float(activeWidth), 0, float(frameWidth), float(frameHeight));
        canvasTarget->PushAxisAlignedClip(strip, D2D1_ANTIALIAS_MODE_ALIASED);
        brush->SetColor(D2D1::ColorF(0, 0, 0));
        canvasTarget->FillRectangle(strip, brush.Get());
        for (size_t index = 0; index < tiles.size(); ++index) {
            auto& tile = tiles[index];
            auto rect = D2D1::RectF(float(tile.x), float(tile.y), float(tile.x + tile.width), float(tile.y + tile.height));
            brush->SetColor(int(index) == pointerTile ? D2D1::ColorF(1, 0, 0) : D2D1::ColorF(0.5f, 0.5f, 0.5f));
            canvasTarget->FillRectangle(D2D1::RectF(rect.left - 2, rect.top - 2, rect.right + 2, rect.bottom + 2), brush.Get());
            ID2D1Bitmap* source = int(index) == active ? activeBitmap.Get()
                : thumbnails[index] && thumbnails[index]->ready ? thumbnails[index]->bitmap.Get() : nullptr;
            if (source) canvasTarget->DrawBitmap(source, rect, 1, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
        }
        canvasTarget->PopAxisAlignedClip();
        HR(canvasTarget->EndDraw());
        finish(context, slot);
    }
};

UINT monitorDpi(HMONITOR monitor) {
    UINT x = 96, y = 96;
    if (!monitor || FAILED(GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &x, &y))) return GetDpiForSystem();
    return x;
}

// The capture device: the GPU that drives `monitor` (WGC hands its frames out there), else the
// first hardware GPU, else WARP. The encoder is measured and chosen afterwards (TailEncoder).
void captureDevice(HMONITOR monitor, ComPtr<ID3D11Device>& device, ComPtr<ID3D11DeviceContext>& context) {
    ComPtr<IDXGIFactory1> factory;
    HR(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    ComPtr<IDXGIAdapter1> chosen, first;
    for (UINT index = 0; !chosen; ++index) {
        ComPtr<IDXGIAdapter1> adapter;
        auto result = factory->EnumAdapters1(index, &adapter);
        if (result == DXGI_ERROR_NOT_FOUND) break;
        HR(result);
        DXGI_ADAPTER_DESC1 desc{};
        HR(adapter->GetDesc1(&desc));
        if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;
        if (!first) first = adapter;
        for (UINT number = 0; monitor && !chosen; ++number) {
            ComPtr<IDXGIOutput> output;
            if (FAILED(adapter->EnumOutputs(number, &output))) break;
            DXGI_OUTPUT_DESC info{};
            if (SUCCEEDED(output->GetDesc(&info)) && info.Monitor == monitor) chosen = adapter;
        }
    }
    if (!chosen) chosen = first;
    constexpr UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    HRESULT created = E_FAIL;
    if (chosen) {
        DXGI_ADAPTER_DESC1 desc{};
        HR(chosen->GetDesc1(&desc));
        std::fprintf(stderr, "adapter=%ls vendor=%04x\n", desc.Description, desc.VendorId);
        created = D3D11CreateDevice(chosen.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags, nullptr, 0,
                                    D3D11_SDK_VERSION, &device, nullptr, &context);
        if (FAILED(created)) std::fprintf(stderr, "D3D11 device hr=%08lx\n", created);
        else std::fprintf(stderr, "videoContext=1 vendorId=%u deviceId=%u\n", desc.VendorId, desc.DeviceId);
    }
    if (FAILED(created)) {
        std::fprintf(stderr, "adapter=WARP\n");
        HR(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
                             D3D11_SDK_VERSION, &device, nullptr, &context));
    }
    ComPtr<ID3D11Multithread> threads;
    HR(context.As(&threads));
    threads->SetMultithreadProtected(TRUE);
}

void streamVideo(bool pattern) {
    target.select();
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    captureDevice(target.monitor, device, context);
    Composer composer;
    const bool composing = !usesVideoProcessor(device.Get()) || (!pattern && (target.strip > 0 || target.composite));
    if (composing) {
        composer.arrange(width, height, target.displays, target.activeIndex, target.strip, target.bounds);
        // Slots and the encoder take the composed frame.
        width = composer.frameWidth;
        height = composer.frameHeight;
    }
    TailEncoder encoder;
    encoder.deliver = deliverEncoded;
    Source source;
    source.card = pattern && (target.selected ? sourceWidth * 3 == sourceHeight * 4 : width == 640 && height == 480);
    source.blue = target.blue;
    if (source.card && !target.selected) { sourceWidth = width; sourceHeight = height; }
    double refresh = 60;
    if (!pattern) {
        target.verify();
        DEVMODEW mode{};
        mode.dmSize = sizeof(mode);
        if (EnumDisplaySettingsW(*target.name ? target.name : nullptr, ENUM_CURRENT_SETTINGS, &mode) && mode.dmDisplayFrequency > 1)
            refresh = mode.dmDisplayFrequency;
    }
    source.setup(device.Get(), context.Get(), false, target.monitor);
    std::fprintf(stderr, "videoContext=1 sourceWidth=%u sourceHeight=%u refreshHz=%.0f\n", sourceWidth, sourceHeight, refresh);
    auto closed = std::make_shared<std::atomic_bool>(false);
    if (source.item) source.item.Closed([closed](auto&&, auto&&) { closed->store(true); });
    if (!pattern && (sourceWidth != UINT(target.bounds.right - target.bounds.left) ||
                     sourceHeight != UINT(target.bounds.bottom - target.bounds.top)))
        videoSizeFailure("sourceSize", __LINE__, target.bounds.right - target.bounds.left, target.bounds.bottom - target.bounds.top,
                         sourceWidth, sourceHeight);
    if (source.card) source.target->SetTransform(D2D1::Matrix3x2F::Scale(sourceWidth / 640.f, sourceHeight / 480.f));
    if (composing) {
        composer.setup(device.Get(), context.Get(), source.input.Get(), sourceWidth, sourceHeight,
                       monitorDpi(target.monitor), target.composite);
        for (size_t index = 0; index < target.displays.size(); ++index)
            if (int(index) != target.activeIndex)
                composer.watch(device.Get(), context.Get(), index, target.displays[index]);
        source.compose = [&composer](ID3D11DeviceContext* context, Slot& slot, int) {
            POINT pointer{};
            bool known = (composer.arrowEnabled || composer.composed()) && GetCursorPos(&pointer) != 0;
            composer.render(context, slot, known, pointer);
        };
    }
    encoder.setup(composer.software ? composer.output() : source.slots[0].texture.Get());
    auto cadence = skydive_video_cadence_init(60, refresh);
    winrt::handle timer(CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS));
    if (!timer) videoFailure(E_FAIL, "timerCreate", __LINE__);
    auto control = GetStdHandle(STD_INPUT_HANDLE);
    double start = nowMs(), lastFrame = start, retry = start;
    int next = 0, pendingTick = 0;
    unsigned noCredit = 0, noSlot = 0;
    Slot* pending = nullptr;
    bool force = target.single;
    double heartbeat = start, refreshAt = 0;
    LARGE_INTEGER requested{};
    int refreshFailures = 0;
    for (;;) {
        if (closed->load()) videoFailure(E_ABORT, "captureClosed", __LINE__);
        encoder.pump();
        if (encoder.keyFrameLost) {
            // Like 'R': the next submission is an IDR of a capture newer than now, which a refreshed
            // capture session provides when the screen is still.
            encoder.keyFrameLost = false;
            pending = nullptr;
            force = true;
            if (!pattern) {
                QueryPerformanceCounter(&requested);
                refreshAt = nowMs() + 50;
            }
        }
        if (target.single && encoder.matched) return;
        DWORD available = 0;
        if (!PeekNamedPipe(control, nullptr, 0, nullptr, &available, nullptr)) break;
        while (available--) {
            BYTE command;
            DWORD received;
            if (!ReadFile(control, &command, 1, &received, nullptr) || !received) return;
            if (command == 'K' || command == 'R') {
                pending = nullptr;
                force = true;
                if (!pattern && (command == 'R' || !refreshAt)) {
                    QueryPerformanceCounter(&requested);
                    refreshAt = nowMs() + 50;
                }
            }
            if ((command == 'H' || command == 'S') && !pattern && cursorHidden != (command == 'H')) {
                cursorHidden = command == 'H';
                // A refused change waits for the next refresh, which applies the current setting.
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
        if (composing) composer.refresh(context.Get(), now);
        if (refreshAt && now >= refreshAt) {
            refreshAt = 0;
            if (source.clock.latest <= requested.QuadPart) {
                target.verify();
                // A failed restart is tried again shortly and ends the stream only if it persists.
                try {
                    source.restart(cursorCaptured());
                    refreshFailures = 0;
                } catch (const winrt::hresult_error& error) {
                    std::fprintf(stderr, "Capture refresh hr=%08lx\n", long(error.code()));
                    if (++refreshFailures >= 5) {
                        std::fprintf(stderr, "videoSite=captureRefresh line=%d refreshFailures=%d\n", __LINE__, refreshFailures);
                        throw;
                    }
                    refreshAt = now + 100;
                }
            }
        }
        bool stalled = !encoder.pending.empty() && now - encoder.pending.begin()->second.submitted > CaptureClock::timeoutMs;
        bool idle = !pattern && encoder.matched > 0 && encoder.credits > 0 && !pending &&
                    encoder.pending.empty() && source.emptyPolls && !noSlot;
        if (idle && now - heartbeat >= 200 && now - lastFrame >= 200) {
            deliverFrame(nullptr, 0, nullptr);
            heartbeat = now;
        }
        if (stalled || (!idle && now - lastFrame > CaptureClock::timeoutMs && !pending && encoder.pending.empty())) {
            std::fprintf(stderr, "Video timeout 2s: emptyPolls=%u staleFrames=%u noCredit=%u noSlot=%u credits=%d submitted=%d matched=%d\n",
                source.emptyPolls, source.staleFrames, noCredit, noSlot, encoder.credits, encoder.submitted, encoder.matched);
            std::fprintf(stderr, "videoSite=%s line=%d emptyPolls=%u staleFrames=%u noCredit=%u noSlot=%u credits=%d submitted=%d matched=%d skipped=%d unmatched=%d\n",
                stalled ? "encoderTimeout" : "captureTimeout", __LINE__, source.emptyPolls, source.staleFrames, noCredit, noSlot,
                encoder.credits, encoder.submitted, encoder.matched, encoder.skipped, encoder.unmatched);
            throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }
        bool fresh = false;
        int tick = int((now-start)*0.06);
        // Like macOS taking the first thumbnails before the stream or an inspect snapshot starts:
        // wait up to a second for every display's first frame.
        bool gated = composing && !composer.thumbnailsReady() && now - start < 1000;
        if (!encoder.credits) ++noCredit;
        else if (!gated && (!target.single || !encoder.submitted) && (!pattern || tick >= next)) {
            auto slot = std::find_if(source.slots.begin(), source.slots.end(), [](const Slot& entry){ return !entry.busy; });
            if (slot == source.slots.end()) ++noSlot;
            else if (source.render(tick, context.Get(), *slot)) {
                if (!pattern) {
                    if (slot->captured.QuadPart <= requested.QuadPart) continue;
                    refreshAt = 0;
                }
                source.emptyPolls = source.staleFrames = noCredit = noSlot = 0;
                pending = &*slot;
                pendingTick = std::max(next, tick);
                fresh = true;
                lastFrame = nowMs();
            }
        }
        if (pending && (fresh || nowMs() >= retry)) {
            double ready = nowMs();
            double delay = skydive_video_cadence_delay(&cadence, ready/1000, fresh);
            if (delay > 0) retry = ready + delay*1000;
            else {
                if (force) {
                    encoder.requestKey();
                    force = false;
                }
                encoder.submit(*pending, pendingTick);
                if (target.single) encoder.finishSingle(*pending, pendingTick);
                next = pendingTick + 1;
                pending = nullptr;
            }
        }
        LARGE_INTEGER wait{};
        wait.QuadPart = pending ? -std::clamp<LONGLONG>(LONGLONG((retry-nowMs())*10000),1,5000) : -5000;
        if (!SetWaitableTimer(timer.get(), &wait, 0, nullptr, nullptr, FALSE)) videoFailure(E_FAIL, "timerSet", __LINE__);
        WaitForSingleObject(timer.get(), 10);
    }
    skydive_video_cadence_reset(&cadence);
}

// ---- --compose-probe: composition without a second monitor ----

FILE* probeOutput = nullptr;
void probeDeliver(const BYTE* data, DWORD length, const Slot&) {
    if (probeOutput) std::fwrite(data, 1, length, probeOutput);
}

void readPixels(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* texture,
                std::vector<BYTE>& pixels, UINT& w, UINT& h) {
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    desc.BindFlags = 0;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    desc.MiscFlags = 0;
    ComPtr<ID3D11Texture2D> staging;
    HR(device->CreateTexture2D(&desc, nullptr, &staging));
    context->CopyResource(staging.Get(), texture);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    HR(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
    w = desc.Width;
    h = desc.Height;
    pixels.resize(size_t(w) * h * 4);
    for (UINT row = 0; row < h; ++row)
        std::memcpy(&pixels[size_t(row) * w * 4], static_cast<BYTE*>(mapped.pData) + size_t(row) * mapped.RowPitch, size_t(w) * 4);
    context->Unmap(staging.Get(), 0);
}

void writeBitmap(const std::wstring& path, const std::vector<BYTE>& pixels, UINT w, UINT h) {
    BITMAPFILEHEADER file{};
    BITMAPINFOHEADER info{};
    info.biSize = sizeof(info);
    info.biWidth = LONG(w);
    info.biHeight = -LONG(h);
    info.biPlanes = 1;
    info.biBitCount = 32;
    file.bfType = 0x4d42;
    file.bfOffBits = sizeof(file) + sizeof(info);
    file.bfSize = DWORD(file.bfOffBits + pixels.size());
    FILE* out = _wfopen(path.c_str(), L"wb");
    if (!out) throw E_FAIL;
    std::fwrite(&file, sizeof(file), 1, out);
    std::fwrite(&info, sizeof(info), 1, out);
    std::fwrite(pixels.data(), 1, pixels.size(), out);
    std::fclose(out);
}

struct ProbeCase {
    const wchar_t* name;
    std::vector<RECT> displays;
    int active;
    bool window;
    POINT pointer;
};

void requireProbeDesktop() {
    using Desktop = WindowCard::Desktop;
    LPWSTR buffer = nullptr;
    DWORD bytes = 0;
    if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION, WTSSessionInfoEx, &buffer, &bytes))
        return;
    auto* info = reinterpret_cast<const WTSINFOEXW*>(buffer);
    Desktop desktop = Desktop::unknown;
    if (info && bytes >= sizeof(*info) && info->Level == 1) {
        const auto& session = info->Data.WTSInfoExLevel1;
        if (session.SessionState == WTSDisconnected) desktop = Desktop::disconnected;
        else if (session.SessionFlags == WTS_SESSIONSTATE_LOCK) desktop = Desktop::locked;
        else if (session.SessionState == WTSActive) desktop = Desktop::available;
    }
    WTSFreeMemory(buffer);
    if (WindowCard::unavailable(desktop)) {
        std::fprintf(stderr, "windowProbe=%s reconnect and unlock the desktop, then rerun --compose-probe\n",
                     desktop == Desktop::disconnected ? "disconnected" : "locked");
        throw HRESULT_FROM_WIN32(ERROR_NOT_READY);
    }
}

int composeProbe(const std::wstring& directory) {
    HMONITOR primary = MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY);
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    captureDevice(primary, device, context);
    MONITORINFO info{sizeof(info)};
    if (!GetMonitorInfoW(primary, &info)) throw E_FAIL;
    RECT main = info.rcMonitor;
    LONG mainWidth = main.right - main.left, mainHeight = main.bottom - main.top;
    RECT left{main.left - 1920, main.top - 120, main.left, main.top + 960};
    RECT portrait{main.right, main.top, main.right + 1080, main.top + 1920};
    POINT center{main.left + mainWidth / 2, main.top + mainHeight / 2};
    POINT onLeft{left.left + 300, left.top + 200};
    std::vector<ProbeCase> cases = {
        {L"landscape-pointer-active", {left, main}, 1, false, center},
        {L"landscape-pointer-left", {left, main}, 1, false, onLeft},
        {L"portrait-active", {main, portrait}, 1, false, {portrait.left + 540, portrait.top + 960}},
        {L"synthetic-window", {left, {0, 0, 640, 480}}, 1, true, {320, 240}},
    };
    std::printf("primary=%ld,%ld %ldx%ld dpi=%u\n", main.left, main.top, mainWidth, mainHeight, monitorDpi(primary));
    int failures = 0;
    for (auto& entry : cases) {
        RECT bounds = entry.displays[entry.active];
        // As the client: logical points are physical pixels over the monitor scale (dpi / 96).
        double scale = monitorDpi(primary) / 96.0;
        SkydiveSize native{double(bounds.right - bounds.left), double(bounds.bottom - bounds.top)};
        SkydiveSize video = skydive_video_size({native.width / scale, native.height / scale}, native, SKYDIVE_DISPLAY_STRIP);
        if (video.width < 2 || video.height < 2) throw E_INVALIDARG;
        Composer composer;
        composer.arrange(UINT(video.width), UINT(video.height), entry.displays, entry.active, SKYDIVE_DISPLAY_STRIP, bounds);
        width = composer.frameWidth;
        height = composer.frameHeight;
        UINT nativeWidth = UINT(native.width), nativeHeight = UINT(native.height);
        Source source;
        ComPtr<ID3D11Texture2D> input;
        if (entry.window) {
            requireProbeDesktop();
            captureCursor = false;
            sourceWidth = nativeWidth;
            sourceHeight = nativeHeight;
            source.card = true;
            source.setup(device.Get(), context.Get(), true, nullptr);
            input = source.input;
        } else {
            input = bgra(device.Get(), nativeWidth, nativeHeight, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
            ComPtr<ID2D1Factory> factory;
            HR(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.GetAddressOf()));
            auto painter = drawOn(factory.Get(), input.Get());
            ComPtr<ID2D1SolidColorBrush> white;
            painter->BeginDraw();
            painter->Clear(D2D1::ColorF(1, 1, 0));
            HR(painter->CreateSolidColorBrush(D2D1::ColorF(1, 1, 1), &white));
            painter->FillRectangle(D2D1::RectF(nativeWidth * 0.6f, nativeHeight * 0.2f, nativeWidth * 0.8f, nativeHeight * 0.35f), white.Get());
            HR(painter->EndDraw());
            // Slots for the NV12 output.
            D3D11_TEXTURE2D_DESC slotDesc{};
            slotDesc.Width = width;
            slotDesc.Height = height;
            slotDesc.Format = DXGI_FORMAT_NV12;
            slotDesc.MipLevels = slotDesc.ArraySize = slotDesc.SampleDesc.Count = 1;
            slotDesc.BindFlags = D3D11_BIND_RENDER_TARGET;
            if (usesVideoProcessor(device.Get())) HR(device->CreateTexture2D(&slotDesc, nullptr, &source.slots[0].texture));
        }
        composer.setup(device.Get(), context.Get(), input.Get(), nativeWidth, nativeHeight, monitorDpi(primary), true);
        for (size_t index = 0; index < entry.displays.size(); ++index)
            if (int(index) != entry.active) composer.paint(device.Get(), index, D2D1::ColorF(0, 0, 1));
        Slot& slot = source.slots[0];
        std::vector<BYTE> pixels;
        UINT w = 0, h = 0;
        if (entry.window) {
            source.compose = [&](ID3D11DeviceContext* ctx, Slot& target, int) { composer.render(ctx, target, true, entry.pointer); };
            WindowCard card;
            using Step = WindowCard::Step;
            double begin = nowMs();
            for (;;) {
                MSG message{};
                while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
                const BYTE* center = nullptr;
                if (source.render(0, context.Get(), slot)) {
                    readPixels(device.Get(), context.Get(), input.Get(), pixels, w, h);
                    center = pixels.data() + (size_t(h * 7 / 10) * w + w * 3 / 4) * 4;
                }
                const auto step = card.observe(nowMs() - begin, center, source.staleFrames);
                if (step == Step::ready) break;
                if (step != Step::wait) requireProbeDesktop();
                if (step == Step::restart) {
                    source.restart(false);
                } else if (step != Step::wait) {
                    std::fprintf(stderr, "windowProbe=%s emptyPolls=%u staleFrames=%u mismatches=%u restarted=%d\n",
                        step == Step::wrongColor ? "wrongColor" : step == Step::stale ? "stale" : "noFrame",
                        source.emptyPolls, source.staleFrames, card.mismatches, int(card.restarted));
                    throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
                }
                Sleep(10);
            }
        } else {
            composer.render(context.Get(), slot, true, entry.pointer);
        }
        readPixels(device.Get(), context.Get(), composer.canvas.Get(), pixels, w, h);
        writeBitmap(directory + L"\\" + entry.name + L".bmp", pixels, w, h);
        auto at = [&](double x, double y) {
            size_t index = (size_t(std::clamp<double>(y, 0, h - 1)) * w + size_t(std::clamp<double>(x, 0, w - 1))) * 4;
            return std::array<int, 3>{pixels[index + 2], pixels[index + 1], pixels[index]};
        };
        auto isNear = [](std::array<int, 3> a, std::array<int, 3> b) {
            return std::abs(a[0] - b[0]) < 24 && std::abs(a[1] - b[1]) < 24 && std::abs(a[2] - b[2]) < 24;
        };
        std::vector<std::string> problems;
        auto& layout = composer.layout;
        if (w != UINT(layout.width) || h != UINT(layout.height)) problems.push_back("size");
        int pointerTile = composer.lastPointerTile;
        for (size_t index = 0; index < composer.tiles.size(); ++index) {
            auto& tile = composer.tiles[index];
            auto outline = at(tile.x - 1, tile.y - 1);
            bool red = int(index) == pointerTile;
            if (!isNear(outline, red ? std::array<int, 3>{255, 0, 0} : std::array<int, 3>{128, 128, 128}))
                problems.push_back("outline " + std::to_string(index));
            auto middle = at(tile.x + tile.width * 0.1, tile.y + tile.height * 0.9);
            if (int(index) != entry.active && !isNear(middle, {0, 0, 255})) problems.push_back("thumbnail " + std::to_string(index));
            if (int(index) == entry.active && !entry.window && !isNear(middle, {255, 255, 0})) problems.push_back("active tile");
        }
        auto corner = at(w - 2, h - 2);
        if (!isNear(corner, {0, 0, 0})) problems.push_back("strip background");
        if (entry.window) {
            if (!isNear(at(layout.active_width * 0.75, layout.active_height * 0.7), {0, 128, 0})) problems.push_back("window card");
        } else if (!isNear(at(2, layout.active_height - 3), {255, 255, 0})) problems.push_back("active area");
        SkydiveRect arrow{};
        bool drawn = skydive_cursor_rect(entry.pointer.x, entry.pointer.y, coreRect(bounds),
            {video.width, video.height}, {composer.arrowSize.width, composer.arrowSize.height},
            composer.hotspotX, composer.hotspotY, true, &arrow);
        int changed = 0;
        if (drawn && !entry.window) {
            for (double y = arrow.y; y < arrow.y + arrow.height; ++y)
                for (double x = arrow.x; x < arrow.x + arrow.width; ++x)
                    if (!isNear(at(x, y), {255, 255, 0})) ++changed;
            if (changed < 10) problems.push_back("arrow missing");
            if (!isNear(at(arrow.x + arrow.width + 4, arrow.y + arrow.height + 4), {255, 255, 0})) problems.push_back("arrow spill");
        }
        if (!drawn && entry.pointer.x >= bounds.left && entry.pointer.x < bounds.right &&
            entry.pointer.y >= bounds.top && entry.pointer.y < bounds.bottom) problems.push_back("arrow rect");
        std::wstring h264 = directory + L"\\" + entry.name + L".h264";
        probeOutput = _wfopen(h264.c_str(), L"wb");
        if (!probeOutput) throw E_FAIL;
        try {
            TailEncoder encoder;
            encoder.deliver = probeDeliver;
            encoder.setup(slot.texture.Get());
            encoder.submit(slot, 0);
            encoder.finishSingle(slot, 0);
        } catch (HRESULT) {
            problems.push_back("encode");
        }
        std::fclose(probeOutput);
        probeOutput = nullptr;
        std::printf("%s %ls frame=%llux%llu active=%llux%llu strip=%lld bottom=%d pointer=%ld,%ld red=%d arrow=%s(%.1f,%.1f %.1fx%.1f) changed=%d hotspot=%.0f,%.0f view=",
            problems.empty() ? "PASS" : "FAIL", entry.name, layout.width, layout.height, layout.active_width,
            layout.active_height, layout.strip, layout.bottom, entry.pointer.x, entry.pointer.y, pointerTile,
            drawn ? "yes" : "no", arrow.x, arrow.y, arrow.width, arrow.height, changed, composer.hotspotX, composer.hotspotY);
        for (BYTE value : slot.viewPayload) std::printf("%02x", value);
        std::printf(" tiles=");
        for (auto& tile : composer.tiles) std::printf("(%g,%g,%g,%g)", tile.x, tile.y, tile.width, tile.height);
        for (auto& problem : problems) std::printf(" !%s", problem.c_str());
        std::printf("\n");
        failures += problems.empty() ? 0 : 1;
    }
    return failures ? 1 : 0;
}

bool integer(const wchar_t* text, LONG& result) {
    wchar_t* end = nullptr;
    errno = 0;
    result = std::wcstol(text, &end, 10);
    return errno == 0 && end != text && *end == 0;
}

int wmain(int argc, wchar_t** argv) {
    if (argc == 3 && !wcscmp(argv[1], L"--compose-probe")) {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        if (FAILED(MFStartup(MF_VERSION))) return 1;
        int result = 1;
        try { result = composeProbe(argv[2]); }
        catch (HRESULT error) { std::fprintf(stderr, "failed=%08lx\n", error); }
        catch (const winrt::hresult_error& error) { std::fprintf(stderr, "WinRT=%08lx\n", long(error.code())); }
        MFShutdown();
        winrt::uninit_apartment();
        return result;
    }
    // --pattern|--primary W H, or the selected display:
    // --pattern|--monitor W H left top width height name single|stream B|G
    //   [system|composite [strip active left top width height ...]]  (cursor mode and thumbnails: --monitor only)
    if (argc != 4 && argc < 11) return 2;
    target.pattern = !wcscmp(argv[1], L"--pattern");
    target.selected = argc >= 11;
    if (!target.pattern && (target.selected ? wcscmp(argv[1], L"--monitor") : wcscmp(argv[1], L"--primary"))) return 2;
    if (target.pattern ? argc != 4 && argc != 11 : target.selected && argc != 12 && (argc < 22 || (argc - 14) % 4)) return 2;
    LONG horizontal, vertical;
    if (!integer(argv[2], horizontal) || !integer(argv[3], vertical)) return 2;
    width = horizontal;
    height = vertical;
    if (!width || !height || width > 8192 || height > 8192 || (width | height) & 1) return 2;
    if (target.selected) {
        RECT& rect = target.bounds;
        if (!integer(argv[4], rect.left) || !integer(argv[5], rect.top) ||
            !integer(argv[6], horizontal) || !integer(argv[7], vertical) ||
            horizontal < LONG(width) || vertical < LONG(height) || horizontal > 16384 || vertical > 16384 ||
            rect.left > LONG_MAX - horizontal || rect.top > LONG_MAX - vertical) return 2;
        rect.right = rect.left + horizontal;
        rect.bottom = rect.top + vertical;
        sourceWidth = horizontal;
        sourceHeight = vertical;
        target.name = argv[8];
        target.single = !wcscmp(argv[9], L"single");
        target.blue = !wcscmp(argv[10], L"B");
        if ((!target.single && wcscmp(argv[9], L"stream")) || (target.pattern && *target.name) ||
            (!target.blue && wcscmp(argv[10], L"G")) || (!target.pattern && target.blue)) return 2;
        if (argc >= 12) {
            target.composite = !wcscmp(argv[11], L"composite");
            if (!target.composite && wcscmp(argv[11], L"system")) return 2;
            captureCursor = !target.composite;
        }
        if (argc >= 14) {
            LONG strip, active;
            if (!integer(argv[12], strip) || !integer(argv[13], active) || strip <= 0 || strip > 512) return 2;
            int count = (argc - 14) / 4;
            if (active < 0 || active >= count || count > 16) return 2;
            for (int index = 0; index < count; ++index) {
                LONG values[4];
                for (int field = 0; field < 4; ++field)
                    if (!integer(argv[14 + index * 4 + field], values[field])) return 2;
                if (values[2] <= 0 || values[3] <= 0 || values[2] > 16384 || values[3] > 16384 ||
                    values[0] > LONG_MAX - values[2] || values[1] > LONG_MAX - values[3]) return 2;
                target.displays.push_back({values[0], values[1], values[0] + values[2], values[1] + values[3]});
            }
            if (!EqualRect(&target.displays[active], &target.bounds)) return 2;
            target.strip = strip;
            target.activeIndex = active;
        }
    }
    if (GetFileType(GetStdHandle(STD_OUTPUT_HANDLE)) != FILE_TYPE_PIPE ||
        GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE) return 2;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    const HRESULT startup = MFStartup(MF_VERSION);
    if (FAILED(startup)) {
        std::fprintf(stderr, "videoSite=mediaStartup line=%d\nfailed=%08lx\n", __LINE__, startup);
        return 1;
    }
    int result = 1;
    try { streamVideo(target.pattern); result = 0; }
    catch (HRESULT error) { std::fprintf(stderr, "failed=%08lx\n", error); }
    catch (const winrt::hresult_error& error) {
        std::fprintf(stderr, "WinRT=%08lx %ls\n", long(error.code()), error.message().c_str());
    }
    MFShutdown();
    winrt::uninit_apartment();
    return result;
}
