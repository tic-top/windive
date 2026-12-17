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
#include <functional>
#include <cstdio>
#include <map>
#include <vector>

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

extern const bool gpuOptimus;
using Microsoft::WRL::ComPtr;
namespace capture = winrt::Windows::Graphics::Capture;
namespace direct = winrt::Windows::Graphics::DirectX;
using Clock = std::chrono::steady_clock;
const auto launch = Clock::now();
double nowMs() { return std::chrono::duration<double, std::milli>(Clock::now() - launch).count(); }

void check(HRESULT result, int line) {
    if (FAILED(result)) {
        std::fprintf(stderr, "line=%d hr=0x%08lx\n", line, result);
        throw result;
    }
}
#define HR(call) check((call), __LINE__)

UINT sourceWidth = 1920, sourceHeight = 1200, width = 1600, height = 1000;
// WGC draws the system cursor into the frames (NativeVideo: default mode, like SCK showsCursor).
bool captureCursor = false;
constexpr int warm = 120, ticks = 720;
LONGLONG pts(int index) { return index * 10000000LL / 60; }

struct Slot {
    LARGE_INTEGER captured{};
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11VideoProcessorOutputView> view;
    bool busy = false;
    double submitted = 0;
    int tick = 0;
    BYTE viewPayload[10]{}; // SVIEW v1 payload of a composed frame, zero otherwise
};

struct Source {
    bool card = false, blue = false;
    HWND window = nullptr;
    capture::GraphicsCaptureItem item{nullptr};
    capture::Direct3D11CaptureFramePool pool{nullptr};
    capture::GraphicsCaptureSession session{nullptr};
    ComPtr<ID2D1RenderTarget> target;
    ComPtr<ID2D1SolidColorBrush> brush;
    ComPtr<IDWriteTextFormat> font;
    ComPtr<ID3D11Texture2D> drawing, input;
    ComPtr<ID3D11VideoContext> video;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorInputView> inputView;
    std::array<Slot, 16> slots;
    long long lastCapture = -1;
    unsigned emptyPolls = 0, staleFrames = 0;
    int drained = 0;
    // Replaces the scale-to-NV12 blit; NativeVideo composes thumbnails and the cursor here.
    std::function<void(ID3D11DeviceContext*, Slot&, int)> compose;

    void setup(ID3D11Device* device, ID3D11DeviceContext* context, bool useWindow, HMONITOR monitor = nullptr, bool software = false) {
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
        if (software) desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        HR(device->CreateTexture2D(&desc, nullptr, &input));
        if (useWindow) {
            window = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, L"STATIC", L"OpenSkydive synthetic GPU probe",
                WS_POPUP, 48, 48, sourceWidth, sourceHeight, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
            if (!window) throw E_FAIL;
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
            ComPtr<IDXGIDevice> dxgi;
            HR(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
            winrt::com_ptr<IInspectable> wrapped;
            HR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(), wrapped.put()));
            pool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
                wrapped.as<direct::Direct3D11::IDirect3DDevice>(), direct::DirectXPixelFormat::B8G8R8A8UIntNormalized,
                3, item.Size());
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled(captureCursor);
            session.StartCapture();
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
        if (software) return;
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
            capture::Direct3D11CaptureFrame frame{nullptr};
            for (int index = 0; index < 3; ++index) {
                auto candidate = pool.TryGetNextFrame();
                if (!candidate) break;
                if (frame) { frame.Close(); ++drained; }
                frame = candidate;
            }
            if (!frame) { ++emptyPolls; return false; }
            QueryPerformanceCounter(&slot.captured);
            if (frame.ContentSize().Width != LONG(sourceWidth) || frame.ContentSize().Height != LONG(sourceHeight))
                throw E_INVALIDARG;
            auto stamp = frame.SystemRelativeTime().count();
            if (stamp <= lastCapture) { ++staleFrames; frame.Close(); return false; }
            lastCapture = stamp;
            auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            ComPtr<ID3D11Texture2D> image;
            HR(access->GetInterface(IID_PPV_ARGS(&image)));
            D3D11_TEXTURE2D_DESC desc{};
            image->GetDesc(&desc);
            if (desc.Width != sourceWidth || desc.Height != sourceHeight || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM)
                throw E_INVALIDARG;
            context->CopyResource(input.Get(), image.Get());
            frame.Close();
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

    ~Source() {
        if (session) session.Close();
        if (pool) pool.Close();
        target.Reset();
        if (window) DestroyWindow(window);
    }
};

ComPtr<IMFMediaType> media(bool output) {
    ComPtr<IMFMediaType> type;
    HR(MFCreateMediaType(&type));
    HR(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    HR(type->SetGUID(MF_MT_SUBTYPE, output ? MFVideoFormat_H264 : MFVideoFormat_NV12));
    HR(MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height));
    HR(MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, 60, 1));
    HR(MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    HR(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    if (output) {
        HR(type->SetUINT32(MF_MT_AVG_BITRATE, 4000000));
        HR(type->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
    }
    return type;
}

int sliceType(const BYTE* data, size_t length) {
    for (size_t index = 0; index + 4 < length; ++index) {
        if (data[index] || data[index+1] || data[index+2] != 1) continue;
        int kind = data[index+3] & 31;
        if (kind != 1 && kind != 5) continue;
        size_t bit = (index+4)*8;
        auto read = [&]() {
            if (bit >= length*8) throw E_FAIL;
            int value = (data[bit/8] >> (7-bit%8)) & 1;
            ++bit;
            return value;
        };
        auto code = [&]() {
            int zeros = 0;
            while (!read()) if (++zeros > 20) throw E_FAIL;
            int value = 1;
            while (zeros--) value = value*2 + read();
            return value-1;
        };
        code();
        return code() % 5;
    }
    return -1;
}

double percentile(std::vector<double> values, int percent) {
    if (values.empty()) return -1;
    std::sort(values.begin(), values.end());
    return values[(values.size()*percent-1)/100];
}

constexpr bool acceptsAdapter(bool optimus, UINT vendor, UINT flags) {
    return !(flags & DXGI_ADAPTER_FLAG_SOFTWARE) && optimus == (vendor == 0x10de);
}

static_assert(acceptsAdapter(false, 0x4d4f4351, 0) && acceptsAdapter(false, 0x17cb, 0), "Qualcomm Adreno");
static_assert(acceptsAdapter(false, 0x8086, 0) && acceptsAdapter(false, 0x1002, 0));
static_assert(acceptsAdapter(true, 0x10de, 0) && !acceptsAdapter(false, 0x10de, 0));
static_assert(!acceptsAdapter(true, 0x4d4f4351, 0) && !acceptsAdapter(false, 0x1414, DXGI_ADAPTER_FLAG_SOFTWARE));

struct VideoAdapter {
    ComPtr<IDXGIAdapter1> adapter;
    DXGI_ADAPTER_DESC1 desc{};
    ComPtr<IMFActivate> encoder;
};

VideoAdapter pickAdapter() {
    ComPtr<IDXGIFactory1> factory;
    HR(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    MFT_REGISTER_TYPE_INFO input{MFMediaType_Video, MFVideoFormat_NV12};
    MFT_REGISTER_TYPE_INFO output{MFMediaType_Video, MFVideoFormat_H264};
    for (UINT index = 0; ; ++index) {
        VideoAdapter candidate;
        auto result = factory->EnumAdapters1(index, &candidate.adapter);
        if (result == DXGI_ERROR_NOT_FOUND) break;
        HR(result);
        HR(candidate.adapter->GetDesc1(&candidate.desc));
        if (!acceptsAdapter(gpuOptimus, candidate.desc.VendorId, candidate.desc.Flags)) continue;
        ComPtr<IMFAttributes> filter;
        HR(MFCreateAttributes(&filter, 1));
        HR(filter->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<const UINT8*>(&candidate.desc.AdapterLuid), sizeof(LUID)));
        IMFActivate** list = nullptr;
        UINT32 count = 0;
        result = MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &input, &output, filter.Get(), &list, &count);
        if (FAILED(result)) {
            std::fprintf(stderr, "H264 MFT enumeration hr=%08lx\n", result);
            continue;
        }
        if (count) candidate.encoder = list[0];
        for (UINT32 entry = 0; entry < count; ++entry) list[entry]->Release();
        CoTaskMemFree(list);
        if (candidate.encoder) return candidate;
    }
    std::fprintf(stderr, "No %s adapter with a hardware H264 MFT\n", gpuOptimus ? "NVIDIA" : "non-NVIDIA");
    throw DXGI_ERROR_NOT_FOUND;
}

struct InvalidEncoderOutput {};

struct Encoder {
    void (*deliver)(const BYTE*, DWORD, const Slot&) = nullptr;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<IMFDXGIDeviceManager> manager;
    MFT_OUTPUT_STREAM_INFO info{};
    int credits = 0, submitted = 0, matched = 0, unknown = 0, bFrames = 0, unparsed = 0;
    std::map<LONGLONG,Slot*> pending;
    std::vector<double> delays, depths;
    double firstSubmit = -1, firstOutput = -1, begin = 0, end = 0, bytes = 0;
    bool drained = false;

    ComPtr<ID3D11Texture2D> readback;
    ComPtr<ID3D11DeviceContext> context;

    void setupHardware(ID3D11Device* device, IMFActivate* selected) {
        activation = selected;
        wchar_t name[256]{};
        activation->GetString(MFT_FRIENDLY_NAME_Attribute, name, 256, nullptr);
        if (!deliver) std::printf("encoder=%ls\n", name);
        HR(activation->ActivateObject(IID_PPV_ARGS(&transform)));
        ComPtr<IMFAttributes> attributes;
        HR(transform->GetAttributes(&attributes));
        HR(attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        HR(transform.As(&events));
        UINT token = 0;
        HR(MFCreateDXGIDeviceManager(&token, &manager));
        HR(manager->ResetDevice(device, token));
        HR(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager.Get())));
    }

    void setup(ID3D11Device* device, const VideoAdapter& selected) {
        if (!selected.adapter) {
            HR(CoCreateInstance(CLSID_CMSH264EncoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)));
            D3D11_TEXTURE2D_DESC desc{};
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.Width = width;
            desc.Height = height;
            desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
            desc.Usage = D3D11_USAGE_STAGING;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            HR(device->CreateTexture2D(&desc, nullptr, &readback));
            device->GetImmediateContext(&context);
            credits = 1;
        } else setupHardware(device, selected.encoder.Get());
        ComPtr<ICodecAPI> api;
        HR(transform.As(&api));
        VARIANT low{}, pictures{};
        low.vt = VT_BOOL;
        low.boolVal = VARIANT_TRUE;
        pictures.vt = VT_UI4;
        pictures.ulVal = 0;
        auto latency = api->SetValue(&CODECAPI_AVLowLatencyMode, &low);
        auto bCount = api->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &pictures);
        HR(transform->SetOutputType(0, media(true).Get(), 0));
        HR(transform->SetInputType(0, media(false).Get(), 0));
        auto latencyAfter = api->SetValue(&CODECAPI_AVLowLatencyMode, &low);
        auto bAfter = api->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &pictures);
        if (!deliver) std::printf("low_latency_hr=%08lx/%08lx b_count_hr=%08lx/%08lx\n", latency, latencyAfter, bCount, bAfter);
        HR(transform->GetOutputStreamInfo(0, &info));
        HR(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        HR(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    }

    void softwareInput(ID3D11Texture2D* image, IMFMediaBuffer** result) {
        const DWORD length = width * height * 3 / 2;
        HR(MFCreateMemoryBuffer(length, result));
        auto buffer = *result;
        HR(buffer->SetCurrentLength(length));
        context->CopyResource(readback.Get(), image);
        D3D11_MAPPED_SUBRESOURCE mapped{};
        HR(context->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        BYTE* luma = nullptr;
        HRESULT locked = buffer->Lock(&luma, nullptr, nullptr);
        if (FAILED(locked)) context->Unmap(readback.Get(), 0);
        HR(locked);
        BYTE* chroma = luma + width * height;
        for (UINT row = 0; row < height; row += 2) {
            const BYTE* top = static_cast<const BYTE*>(mapped.pData) + row * mapped.RowPitch;
            for (UINT column = 0; column < width; column += 2) {
                int red = 0, green = 0, blue = 0;
                for (UINT line = 0; line < 2; ++line) {
                    const BYTE* pixel = top + line * mapped.RowPitch + column * 4;
                    for (UINT offset = 0; offset < 2; ++offset, pixel += 4) {
                        blue += pixel[0]; green += pixel[1]; red += pixel[2];
                        luma[(row + line) * width + column + offset] = BYTE(16 + ((66 * pixel[2] + 129 * pixel[1] + 25 * pixel[0] + 128) >> 8));
                    }
                }
                *chroma++ = BYTE(128 + ((-38 * red - 74 * green + 112 * blue + 512) >> 10));
                *chroma++ = BYTE(128 + ((112 * red - 94 * green - 18 * blue + 512) >> 10));
            }
        }
        context->Unmap(readback.Get(), 0);
        HR(buffer->Unlock());
    }

    void submit(Slot& slot, int tick) {
        ComPtr<IMFMediaBuffer> buffer;
        ComPtr<IMFSample> sample;
        if (readback) softwareInput(slot.texture.Get(), &buffer);
        else HR(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), slot.texture.Get(), 0, FALSE, &buffer));
        HR(MFCreateSample(&sample));
        HR(sample->AddBuffer(buffer.Get()));
        HR(sample->SetSampleTime(pts(tick)));
        HR(sample->SetSampleDuration(pts(tick+1)-pts(tick)));
        slot.tick = tick;
        slot.submitted = nowMs();
        HR(transform->ProcessInput(0, sample.Get(), 0));
        if (firstSubmit < 0) firstSubmit = slot.submitted;
        slot.busy = true;
        pending.emplace(pts(tick), &slot);
        if (!deliver && tick >= warm) depths.push_back(double(pending.size()));
        ++submitted;
        --credits;
    }

    void output() {
        MFT_OUTPUT_DATA_BUFFER result{};
        ComPtr<IMFSample> sample;
        if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            ComPtr<IMFMediaBuffer> storage;
            HR(MFCreateSample(&sample));
            HR(MFCreateMemoryBuffer(std::max<DWORD>(info.cbSize, width*height*2), &storage));
            HR(sample->AddBuffer(storage.Get()));
            result.pSample = sample.Get();
        }
        DWORD status = 0;
        auto outcome = transform->ProcessOutput(0, 1, &result, &status);
        double finished = nowMs();
        if (result.pEvents) result.pEvents->Release();
        if (!sample) sample.Attach(result.pSample);
        if (outcome == MF_E_TRANSFORM_NEED_MORE_INPUT) return;
        HR(outcome);
        if (!sample) return;
        LONGLONG stamp;
        HR(sample->GetSampleTime(&stamp));
        ComPtr<IMFMediaBuffer> data;
        HR(sample->ConvertToContiguousBuffer(&data));
        BYTE* pointer = nullptr;
        DWORD length = 0;
        HR(data->Lock(&pointer, nullptr, &length));
        if (deliver) {
            auto found = pending.find(stamp);
            if (found == pending.end() || !length) {
                data->Unlock();
                std::fprintf(stderr, "H264 output: %s pts=%lld oldest=%lld bytes=%lu pending=%zu submitted=%d matched=%d\n",
                    length ? "unmatched_pts" : "empty_sample", stamp, pending.empty() ? -1LL : pending.begin()->first,
                    length, pending.size(), submitted, matched);
                throw InvalidEncoderOutput{};
            }
            try { deliver(pointer, length, *found->second); }
            catch (...) { data->Unlock(); throw; }
            HR(data->Unlock());
            found->second->busy = false;
            pending.erase(found);
            ++matched;
            return;
        }
        int type = sliceType(pointer, length);
        HR(data->Unlock());
        if (!length) return;
        if (type == 1) ++bFrames;
        if (type < 0) ++unparsed;
        auto match = pending.find(stamp);
        if (match == pending.end()) {
            if (!unknown) std::fprintf(stderr, "unmatched_pts=%lld\n", stamp);
            ++unknown;
            return;
        }
        auto& slot = *match->second;
        if (firstOutput < 0) firstOutput = finished;
        if (slot.tick >= warm) {
            if (delays.empty()) begin = finished;
            else bytes += length;
            end = finished;
            delays.push_back(finished-slot.submitted);
        }
        slot.busy = false;
        pending.erase(match);
        ++matched;
    }

    void pump() {
        if (readback) {
            if (!credits) {
                while (!pending.empty()) {
                    auto before = pending.size();
                    output();
                    if (pending.size() == before) break;
                }
                credits = 1;
            }
            return;
        }
        for (;;) {
            ComPtr<IMFMediaEvent> event;
            HRESULT next = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event);
            if (next == MF_E_NO_EVENTS_AVAILABLE) break;
            HR(next);
            HRESULT status;
            HR(event->GetStatus(&status));
            HR(status);
            MediaEventType type;
            HR(event->GetType(&type));
            if (type == METransformNeedInput) ++credits;
            if (type == METransformHaveOutput) output();
            if (type == METransformDrainComplete) drained = true;
        }
    }

    ~Encoder() { if (activation) activation->ShutdownObject(); }
};

#ifndef NATIVE_VIDEO
int measure(bool useWindow) {
    auto selected = pickAdapter();
    std::printf("adapter=%ls source=%s\n", selected.desc.Description, useWindow ? "own-window" : "texture");
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    HR(D3D11CreateDevice(selected.adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
        &device, nullptr, &context));
    ComPtr<ID3D11Multithread> threads;
    HR(context.As(&threads));
    threads->SetMultithreadProtected(TRUE);
    Source source;
    source.setup(device.Get(), context.Get(), useWindow);
    Encoder encoder;
    encoder.setup(device.Get(), selected);
    winrt::handle timer(CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS));
    if (!timer) throw E_FAIL;
    int late = 0, blocked = 0, noFrame = 0, tick = 0;
    double start = nowMs();
    std::printf("ready_ms=%.3f\n", start);
    for (;;) {
        if (GetAsyncKeyState(VK_ESCAPE) & 0x8000) throw E_ABORT;
        MSG message{};
        while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
        if (useWindow && !IsWindow(source.window)) throw E_ABORT;
        encoder.pump();
        if (tick == ticks) break;
        double elapsed = nowMs()-start;
        int due = std::min(ticks, int(elapsed*60/1000));
        if (due >= tick) {
            late += due-tick;
            tick = due;
            if (tick == ticks) break;
            auto slot = std::find_if(source.slots.begin(), source.slots.end(), [](auto& entry) { return !entry.busy; });
            if (!encoder.credits || slot == source.slots.end()) ++blocked;
            else if (!source.render(tick, context.Get(), *slot)) ++noFrame;
            else encoder.submit(*slot, tick);
            ++tick;
        } else {
            LARGE_INTEGER wait{};
            wait.QuadPart = -2000;
            if (!SetWaitableTimer(timer.get(), &wait, 0, nullptr, nullptr, FALSE)) throw E_FAIL;
            WaitForSingleObject(timer.get(), 10);
        }
    }
    HR(encoder.transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0));
    HR(encoder.transform->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0));
    double drainStart = nowMs();
    while (!encoder.drained && nowMs()-drainStart < 2000) {
        encoder.pump();
        if (encoder.pending.empty()) break;
        SwitchToThread();
    }
    auto& delays = encoder.delays;
    double span = encoder.end-encoder.begin;
    std::printf("first_submit_ms=%.3f first_output_ms=%.3f first_latency_ms=%.3f submitted=%d matched=%d pending=%zu unknown=%d b_frames=%d unparsed=%d\n",
        encoder.firstSubmit, encoder.firstOutput, encoder.firstOutput-encoder.firstSubmit, encoder.submitted,
        encoder.matched, encoder.pending.size(), encoder.unknown, encoder.bFrames, encoder.unparsed);
    std::printf("late=%d blocked=%d no_source=%d discarded=%d missed=%d stable=%zu stable_missed=%d fps=%.3f kbps=%.3f latency_ms=%.3f/%.3f depth=%.0f/%.0f/%.0f\n",
        late, blocked, noFrame, source.drained, ticks-encoder.matched, delays.size(), ticks-warm-int(delays.size()),
        span > 0 ? (delays.size()-1)*1000.0/span : 0, span > 0 ? encoder.bytes*8/span : 0,
        percentile(delays,50), percentile(delays,95), percentile(encoder.depths,50),
        percentile(encoder.depths,95), percentile(encoder.depths,100));
    return delays.size() >= 60 && !encoder.unknown && encoder.pending.empty() && !encoder.bFrames && !encoder.unparsed ? 0 : 1;
}

int wmain(int argc, wchar_t** argv) {
    if (argc > 2 || (argc == 2 && wcscmp(argv[1], L"--window"))) {
        std::fprintf(stderr, "Usage: %ls [--window]\n", argv[0]);
        return 2;
    }
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    if (FAILED(MFStartup(MF_VERSION))) return 1;
    int result = 1;
    try { result = measure(argc == 2); }
    catch (HRESULT error) { std::fprintf(stderr, "failed=0x%08lx\n", error); }
    catch (const winrt::hresult_error& error) { std::fprintf(stderr, "WinRT=%08lx %ls\n", long(error.code()), error.message().c_str()); }
    MFShutdown();
    winrt::uninit_apartment();
    return result;
}
#endif
