// The capture source of NativeVideo (included by Capture/GpuVideo.cpp): WGC or a synthetic card,
// scaled into NV12 slots on the capture GPU. The standalone benchmark that once lived here was
// replaced by TailRemote's own encoder measurement (third_party/tailremote, Capture/TailEncoder.h).
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <d2d1.h>
#include <dwrite.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>
#include <strmif.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <functional>
#include <cstdio>
#include <map>
#include <vector>
#include "../Capture/CaptureClock.h"
#include "../third_party/tailremote/GraphicsCapture.h"

#pragma comment(lib,"d3d11.lib")
#pragma comment(lib,"dxgi.lib")
#pragma comment(lib,"d2d1.lib")
#pragma comment(lib,"dwrite.lib")
#pragma comment(lib,"mfplat.lib")
#pragma comment(lib,"mfuuid.lib")
#pragma comment(lib,"wmcodecdspuuid.lib")
#pragma comment(lib,"mf.lib")
#pragma comment(lib,"strmiids.lib")
#pragma comment(lib,"user32.lib")
#pragma comment(lib,"windowsapp.lib")
#pragma comment(lib,"ole32.lib")
#pragma comment(lib,"oleaut32.lib")

using Microsoft::WRL::ComPtr;
namespace capture = winrt::Windows::Graphics::Capture;
namespace direct = winrt::Windows::Graphics::DirectX;
using Clock = std::chrono::steady_clock;
const auto launch = Clock::now();
double nowMs() { return std::chrono::duration<double, std::milli>(Clock::now() - launch).count(); }

[[noreturn]] void videoFailure(HRESULT result, const char* site, int line) {
    std::fprintf(stderr, "videoSite=%s line=%d\n", site, line);
    throw result;
}

[[noreturn]] void videoSizeFailure(const char* site, int line, LONGLONG expectedWidth, LONGLONG expectedHeight,
                                  LONGLONG actualWidth, LONGLONG actualHeight) {
    std::fprintf(stderr, "videoSite=%s line=%d expectedWidth=%lld expectedHeight=%lld actualWidth=%lld actualHeight=%lld\n",
                 site, line, expectedWidth, expectedHeight, actualWidth, actualHeight);
    throw E_INVALIDARG;
}

void check(HRESULT result, int line, const char* site) {
    if (FAILED(result)) {
        std::fprintf(stderr, "line=%d hr=0x%08lx\n", line, result);
        videoFailure(result, site, line);
    }
}
#define HR(call) check((call), __LINE__, "sourceHr")

UINT sourceWidth = 1920, sourceHeight = 1200, width = 1600, height = 1000;
// WGC draws the system cursor into the frames (NativeVideo: default mode, like SCK showsCursor).
bool captureCursor = false;

struct Slot {
    LARGE_INTEGER captured{};
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11VideoProcessorOutputView> view;
    bool busy = false;
    double submitted = 0;
    int tick = 0;
    BYTE viewPayload[10]{}; // SVIEW v1 payload of a composed frame, zero otherwise
};

using WgcCapture = tv::CapturePool<capture::Direct3D11CaptureFramePool, capture::GraphicsCaptureSession>;

bool usesVideoProcessor(ID3D11Device* device) {
    return (device->GetCreationFlags() & D3D11_CREATE_DEVICE_VIDEO_SUPPORT) != 0;
}

direct::Direct3D11::IDirect3DDevice wrapCaptureDevice(ID3D11Device* device) {
    ComPtr<IDXGIDevice> dxgi;
    HR(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
    winrt::com_ptr<IInspectable> wrapped;
    HR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(), wrapped.put()));
    return wrapped.as<direct::Direct3D11::IDirect3DDevice>();
}

void startCapture(WgcCapture& frames, const direct::Direct3D11::IDirect3DDevice& device,
                  const capture::GraphicsCaptureItem& item, bool cursor) {
    frames.start(item, cursor, [&](int depth) {
        return capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
            device, direct::DirectXPixelFormat::B8G8R8A8UIntNormalized, depth, item.Size());
    });
}

void copyCapture(const capture::Direct3D11CaptureFrame& frame, ID3D11DeviceContext* context,
                 ID3D11Texture2D* destination, UINT expectedWidth, UINT expectedHeight) {
    auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
    ComPtr<ID3D11Texture2D> image;
    HR(access->GetInterface(IID_PPV_ARGS(&image)));
    D3D11_TEXTURE2D_DESC desc{};
    image->GetDesc(&desc);
    if (desc.Width != expectedWidth || desc.Height != expectedHeight || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM) {
        std::fprintf(stderr, "videoSite=textureSize line=%d expectedWidth=%u expectedHeight=%u actualWidth=%u actualHeight=%u expectedFormat=%d format=%d\n",
                     __LINE__, expectedWidth, expectedHeight, desc.Width, desc.Height, int(DXGI_FORMAT_B8G8R8A8_UNORM), int(desc.Format));
        throw E_INVALIDARG;
    }
    context->CopyResource(destination, image.Get());
}

struct Source {
    bool card = false, blue = false;
    HWND window = nullptr;
    capture::GraphicsCaptureItem item{nullptr};
    WgcCapture frames{3};
    direct::Direct3D11::IDirect3DDevice captureDevice{nullptr};
    ComPtr<ID2D1RenderTarget> target;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<IDWriteTextFormat> font;
    ComPtr<ID3D11Texture2D> drawing, input;
    ComPtr<ID3D11VideoContext> video;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorInputView> inputView;
    std::array<Slot, 16> slots;
    CaptureClock clock;
    LARGE_INTEGER frequency{};
    unsigned emptyPolls = 0, staleFrames = 0;
    // Replaces the scale-to-NV12 blit; NativeVideo composes thumbnails and the cursor here.
    std::function<void(ID3D11DeviceContext*, Slot&, int)> compose;

    void setup(ID3D11Device* device, ID3D11DeviceContext* context, bool useWindow, HMONITOR monitor = nullptr) {
        if (monitor) {
            auto interop = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
            HR(interop->CreateForMonitor(monitor, winrt::guid_of<capture::GraphicsCaptureItem>(), winrt::put_abi(item)));
            sourceWidth = item.Size().Width;
            sourceHeight = item.Size().Height;
        }
        ComPtr<ID2D1Factory> factory;
        HR(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.GetAddressOf()));
        auto properties = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_DEFAULT,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = sourceWidth;
        desc.Height = sourceHeight;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        if (!usesVideoProcessor(device)) desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        HR(device->CreateTexture2D(&desc, nullptr, &input));
        if (useWindow) {
            window = CreateWindowExW(WS_EX_APPWINDOW, L"STATIC", L"OpenSkydive synthetic GPU probe",
                WS_POPUP, 48, 48, sourceWidth, sourceHeight, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
            if (!window) videoFailure(E_FAIL, "sourceWindow", __LINE__);
            ShowWindow(window, SW_SHOWNOACTIVATE);
            UpdateWindow(window);
            ComPtr<ID2D1HwndRenderTarget> surface;
            HR(factory->CreateHwndRenderTarget(properties, D2D1::HwndRenderTargetProperties(window,
                D2D1::SizeU(sourceWidth, sourceHeight), D2D1_PRESENT_OPTIONS_IMMEDIATELY), &surface));
            target = surface;
            auto interop = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
            HR(interop->CreateForWindow(window, winrt::guid_of<capture::GraphicsCaptureItem>(), winrt::put_abi(item)));
        }
        if (item) {
            if (!QueryPerformanceFrequency(&frequency)) videoFailure(E_FAIL, "clockFrequency", __LINE__);
            captureDevice = wrapCaptureDevice(device);
            if (!window) restart(captureCursor);
        } else {
            desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            HR(device->CreateTexture2D(&desc, nullptr, &drawing));
            ComPtr<IDXGISurface> surface;
            HR(drawing.As(&surface));
            HR(factory->CreateDxgiSurfaceRenderTarget(surface.Get(), properties, &target));
        }
        ComPtr<IDWriteFactory> writer;
        HR(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
            reinterpret_cast<IUnknown**>(writer.GetAddressOf())));
        HR(writer->CreateTextFormat(L"Consolas", nullptr, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL, 28, L"en-us", &font));
        if (target) HR(target->CreateSolidColorBrush(D2D1::ColorF(0xffffff), &brush));
        if (window) {
            draw(0);
            restart(captureCursor);
        }
        if (!usesVideoProcessor(device)) return;
        ComPtr<ID3D11VideoDevice> hardware;
        HR(device->QueryInterface(IID_PPV_ARGS(&hardware)));
        HR(context->QueryInterface(IID_PPV_ARGS(&video)));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
        content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        content.InputFrameRate = content.OutputFrameRate = {60, 1};
        content.InputWidth = sourceWidth;
        content.InputHeight = sourceHeight;
        content.OutputWidth = width;
        content.OutputHeight = height;
        content.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
        HR(hardware->CreateVideoProcessorEnumerator(&content, &enumerator));
        HR(hardware->CreateVideoProcessor(enumerator.Get(), 0, &processor));
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC in{};
        in.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        HR(hardware->CreateVideoProcessorInputView(input.Get(), enumerator.Get(), &in, &inputView));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC out{};
        out.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        desc.Format = DXGI_FORMAT_NV12;
        desc.Width = width;
        desc.Height = height;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        for (auto& slot : slots) {
            HR(device->CreateTexture2D(&desc, nullptr, &slot.texture));
            HR(hardware->CreateVideoProcessorOutputView(slot.texture.Get(), enumerator.Get(), &out, &slot.view));
        }
        RECT src{0,0,LONG(sourceWidth),LONG(sourceHeight)}, dst{0,0,LONG(width),LONG(height)};
        video->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        video->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &src);
        video->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &dst);
    }

    void draw(int tick) {
        target->BeginDraw();
        if (card) {
            target->Clear(D2D1::ColorF(0xe1e6ef));
            brush->SetColor(D2D1::ColorF(blue ? 0x0000ff : 0x008000));
            target->FillRectangle(blue ? D2D1::RectF(145,130,270,220) : D2D1::RectF(410,295,550,380), brush.Get());
            HR(target->EndDraw());
            return;
        }
        target->Clear(D2D1::ColorF(0x14263b));
        brush->SetColor(D2D1::ColorF(0xe1e6ef));
        for (int row = 0; row < 24; row++) {
            wchar_t text[100];
            int length = swprintf_s(text, L"OpenSkydive  %02d   GPU / NV12 / H.264   0123456789    frame %04d", row, tick);
            target->DrawText(text, length, font.Get(), D2D1::RectF(60, row*48.f+10, 1880, row*48.f+54), brush.Get());
        }
        float left = float((tick * 17) % 1600);
        brush->SetColor(D2D1::ColorF(0x32d7ab));
        target->FillRectangle(D2D1::RectF(left, 420, left+270, 680), brush.Get());
        HR(target->EndDraw());
    }

    bool render(int tick, ID3D11DeviceContext* context, Slot& slot) {
        if (target) draw(tick);
        if (item) {
            CaptureClock::Result result{};
            const bool received = frames.read([&](const auto& frame) {
                LARGE_INTEGER acquired{};
                QueryPerformanceCounter(&acquired);
                const auto size = frame.ContentSize();
                if (size.Width != LONG(sourceWidth) || size.Height != LONG(sourceHeight))
                    videoSizeFailure("frameSize", __LINE__, sourceWidth, sourceHeight, size.Width, size.Height);
                result = clock.capture(frame, frequency.QuadPart, acquired.QuadPart, slot.captured.QuadPart, [&](const auto& fresh) {
                    copyCapture(fresh, context, input.Get(), sourceWidth, sourceHeight);
                });
            });
            if (!received) { ++emptyPolls; return false; }
            switch (result) {
            case CaptureClock::Result::stale:
                ++staleFrames;
                return false;
            case CaptureClock::Result::invalid:
                std::fprintf(stderr, "videoSite=clockInput line=%d frequency=%lld\n", __LINE__, frequency.QuadPart);
                throw E_INVALIDARG;
            case CaptureClock::Result::overflow:
                videoFailure(E_INVALIDARG, "clockCounter", __LINE__);
            case CaptureClock::Result::outOfRange:
                std::fprintf(stderr, "videoSite=clockLead line=%d leadUs=%.0f limitUs=%d\n", __LINE__,
                             std::ceil(clock.lead * 1000000.0 / frequency.QuadPart), CaptureClock::timeoutMs * 1000);
                throw E_INVALIDARG;
            case CaptureClock::Result::fresh:
                if (!clock.reportedLead && clock.lead > frequency.QuadPart / 50) {
                    std::fprintf(stderr, "videoContext=1 leadUs=%.0f\n", std::ceil(clock.lead * 1000000.0 / frequency.QuadPart));
                    clock.reportedLead = true;
                }
                break;
            }
        } else {
            QueryPerformanceCounter(&slot.captured);
            context->CopyResource(input.Get(), drawing.Get());
        }
        if (compose) {
            compose(context, slot, tick);
            return true;
        }
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = inputView.Get();
        HR(video->VideoProcessorBlt(processor.Get(), slot.view.Get(), tick, 1, &stream));
        context->Flush();
        return true;
    }

    // A new frame pool with each session: Snapdragon (Adreno X1-85, 2026-12-17) refuses a second
    // session on a pool whose first session was closed (E_UNEXPECTED), so a refresh replaces both.
    void restart(bool captureCursor) {
        startCapture(frames, captureDevice, item, captureCursor);
    }

    ~Source() {
        frames.cleanup();
        target.Reset();
        if (window) DestroyWindow(window);
    }
};
