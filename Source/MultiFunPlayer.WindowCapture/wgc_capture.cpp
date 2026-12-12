#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dwmapi.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <inspectable.h>
#include <roapi.h>

#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <vector>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "windowsapp.lib")
#pragma comment(lib, "user32.lib")

namespace wgc = winrt::Windows::Graphics::Capture;
namespace wgd = winrt::Windows::Graphics::DirectX;
namespace wgd11 = winrt::Windows::Graphics::DirectX::Direct3D11;

namespace
{
struct CaptureSession
{
    HWND hwnd = nullptr;
    winrt::com_ptr<ID3D11Device> d3dDevice;
    winrt::com_ptr<ID3D11DeviceContext> d3dContext;
    wgd11::IDirect3DDevice winrtDevice{ nullptr };
    wgc::GraphicsCaptureItem item{ nullptr };
    wgc::Direct3D11CaptureFramePool framePool{ nullptr };
    wgc::GraphicsCaptureSession session{ nullptr };
    winrt::event_token frameArrivedToken{};
    winrt::event_token closedToken{};
    winrt::Windows::Graphics::SizeInt32 lastPoolSize{ 0, 0 };

    winrt::com_ptr<ID3D11Texture2D> stagingTex;
    UINT stagingW = 0;
    UINT stagingH = 0;

    std::atomic<bool> alive{ true };
    std::atomic<int> desiredMaxWidth{ 720 };
    std::atomic<uint64_t> lastReadbackTickMs{ 0 };

    std::mutex callbackMutex;
    std::mutex frameMutex;
    std::vector<uint8_t> latestBgra;
    int latestW = 0;
    int latestH = 0;
    uint64_t latestSeq = 0;

    void EnsureStaging(UINT w, UINT h)
    {
        if (stagingTex && stagingW == w && stagingH == h)
            return;

        stagingTex = nullptr;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        if (SUCCEEDED(d3dDevice->CreateTexture2D(&desc, nullptr, stagingTex.put())))
        {
            stagingW = w;
            stagingH = h;
        }
        else
        {
            stagingW = 0;
            stagingH = 0;
        }
    }

    void ComputeClientCrop(UINT texW, UINT texH, UINT& outX, UINT& outY, UINT& outW, UINT& outH) const
    {
        outX = 0;
        outY = 0;
        outW = texW;
        outH = texH;

        RECT clientRc{};
        if (!GetClientRect(hwnd, &clientRc))
            return;

        int cw = clientRc.right - clientRc.left;
        int ch = clientRc.bottom - clientRc.top;
        if (cw <= 8 || ch <= 8)
            return;

        POINT clientOrigin{ 0, 0 };
        if (!ClientToScreen(hwnd, &clientOrigin))
            return;

        RECT winRc{};
        if (FAILED(DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &winRc, sizeof(winRc))))
        {
            if (!GetWindowRect(hwnd, &winRc))
                return;
        }

        int offX = clientOrigin.x - winRc.left;
        int offY = clientOrigin.y - winRc.top;
        if (offX < 0) offX = 0;
        if (offY < 0) offY = 0;

        if (static_cast<UINT>(offX) >= texW || static_cast<UINT>(offY) >= texH)
            return;

        UINT maxW = texW - static_cast<UINT>(offX);
        UINT maxH = texH - static_cast<UINT>(offY);
        UINT clampedW = std::min(static_cast<UINT>(cw), maxW);
        UINT clampedH = std::min(static_cast<UINT>(ch), maxH);
        if (clampedW < 8 || clampedH < 8)
            return;

        outX = static_cast<UINT>(offX);
        outY = static_cast<UINT>(offY);
        outW = clampedW;
        outH = clampedH;
    }

    void OnFrameArrived(wgc::Direct3D11CaptureFramePool const& sender, winrt::Windows::Foundation::IInspectable const&)
    {
        std::lock_guard<std::mutex> cbLock(callbackMutex);
        if (!alive.load(std::memory_order_acquire))
            return;

        try
        {
            auto frame = sender.TryGetNextFrame();
            if (!frame)
                return;

            auto contentSize = frame.ContentSize();
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
                return;

            if (contentSize.Width != lastPoolSize.Width || contentSize.Height != lastPoolSize.Height)
            {
                lastPoolSize = contentSize;
                sender.Recreate(winrtDevice, wgd::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, contentSize);
            }

            // 限流至最高 ~30 FPS，避免 240 FPS 游戏导致过多 GPU 回读
            uint64_t nowMs = GetTickCount64();
            uint64_t prevMs = lastReadbackTickMs.load(std::memory_order_relaxed);
            if (prevMs != 0 && nowMs - prevMs < 30)
                return;
            lastReadbackTickMs.store(nowMs, std::memory_order_relaxed);

            auto surface = frame.Surface();
            if (!surface)
                return;

            auto access = surface.as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            winrt::com_ptr<ID3D11Texture2D> srcTex;
            if (FAILED(access->GetInterface(IID_PPV_ARGS(srcTex.put()))) || !srcTex)
                return;

            D3D11_TEXTURE2D_DESC srcDesc{};
            srcTex->GetDesc(&srcDesc);
            if (srcDesc.Width < 8 || srcDesc.Height < 8)
                return;

            UINT cropX = 0, cropY = 0, cropW = srcDesc.Width, cropH = srcDesc.Height;
            ComputeClientCrop(srcDesc.Width, srcDesc.Height, cropX, cropY, cropW, cropH);

            EnsureStaging(cropW, cropH);
            if (!stagingTex)
                return;

            D3D11_BOX box{};
            box.left = cropX;
            box.top = cropY;
            box.front = 0;
            box.right = cropX + cropW;
            box.bottom = cropY + cropH;
            box.back = 1;

            d3dContext->CopySubresourceRegion(stagingTex.get(), 0, 0, 0, 0, srcTex.get(), 0, &box);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(d3dContext->Map(stagingTex.get(), 0, D3D11_MAP_READ, 0, &mapped)))
                return;

            int maxW = std::clamp(desiredMaxWidth.load(std::memory_order_relaxed), 160, 2560);
            int dstW = static_cast<int>(cropW);
            int dstH = static_cast<int>(cropH);
            if (dstW > maxW)
            {
                dstH = std::max(1, static_cast<int>(static_cast<double>(cropH) * maxW / static_cast<double>(cropW) + 0.5));
                dstW = maxW;
            }

            std::vector<uint8_t> out(static_cast<size_t>(dstW) * static_cast<size_t>(dstH) * 4);
            const auto* srcBase = static_cast<const uint8_t*>(mapped.pData);
            const UINT srcPitch = mapped.RowPitch;

            if (dstW == static_cast<int>(cropW) && dstH == static_cast<int>(cropH))
            {
                for (int y = 0; y < dstH; ++y)
                {
                    std::memcpy(out.data() + static_cast<size_t>(y) * dstW * 4, srcBase + static_cast<size_t>(y) * srcPitch, static_cast<size_t>(dstW) * 4);
                }
            }
            else
            {
                // 快速双线性缩放到目标预览宽度
                const double scaleX = static_cast<double>(cropW - 1) / std::max(1, dstW - 1);
                const double scaleY = static_cast<double>(cropH - 1) / std::max(1, dstH - 1);
                for (int y = 0; y < dstH; ++y)
                {
                    double fy = y * scaleY;
                    int y0 = static_cast<int>(fy);
                    int y1 = std::min(y0 + 1, static_cast<int>(cropH) - 1);
                    int wy = static_cast<int>((fy - y0) * 256.0);
                    int iwy = 256 - wy;

                    const uint8_t* row0 = srcBase + static_cast<size_t>(y0) * srcPitch;
                    const uint8_t* row1 = srcBase + static_cast<size_t>(y1) * srcPitch;
                    uint8_t* dstRow = out.data() + static_cast<size_t>(y) * dstW * 4;

                    for (int x = 0; x < dstW; ++x)
                    {
                        double fx = x * scaleX;
                        int x0 = static_cast<int>(fx);
                        int x1 = std::min(x0 + 1, static_cast<int>(cropW) - 1);
                        int wx = static_cast<int>((fx - x0) * 256.0);
                        int iwx = 256 - wx;

                        const uint8_t* p00 = row0 + x0 * 4;
                        const uint8_t* p10 = row0 + x1 * 4;
                        const uint8_t* p01 = row1 + x0 * 4;
                        const uint8_t* p11 = row1 + x1 * 4;

                        for (int c = 0; c < 3; ++c)
                        {
                            int top = p00[c] * iwx + p10[c] * wx;
                            int bot = p01[c] * iwx + p11[c] * wx;
                            dstRow[x * 4 + c] = static_cast<uint8_t>((top * iwy + bot * wy + 32768) >> 16);
                        }
                        dstRow[x * 4 + 3] = 255;
                    }
                }
            }

            d3dContext->Unmap(stagingTex.get(), 0);

            {
                std::lock_guard<std::mutex> lk(frameMutex);
                latestBgra.swap(out);
                latestW = dstW;
                latestH = dstH;
                latestSeq++;
            }
        }
        catch (...)
        {
        }
    }
};

void EnsureWinRtInitialized()
{
    HRESULT hr = RoInitialize(RO_INIT_MULTITHREADED);
    (void)hr; // S_OK, S_FALSE, or RPC_E_CHANGED_MODE are all acceptable
}
} // namespace

extern "C"
{
__declspec(dllexport) void* __stdcall WgcStartCapture(HWND hwnd)
{
    if (!hwnd || !IsWindow(hwnd))
        return nullptr;

    try
    {
        EnsureWinRtInitialized();

        if (!wgc::GraphicsCaptureSession::IsSupported())
            return nullptr;

        auto* cap = new CaptureSession();
        cap->hwnd = hwnd;

        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1 };
        HRESULT hr = D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            flags,
            levels,
            static_cast<UINT>(std::size(levels)),
            D3D11_SDK_VERSION,
            cap->d3dDevice.put(),
            nullptr,
            cap->d3dContext.put());

        if (FAILED(hr))
        {
            hr = D3D11CreateDevice(
                nullptr,
                D3D_DRIVER_TYPE_WARP,
                nullptr,
                flags,
                levels,
                static_cast<UINT>(std::size(levels)),
                D3D11_SDK_VERSION,
                cap->d3dDevice.put(),
                nullptr,
                cap->d3dContext.put());
        }
        if (FAILED(hr) || !cap->d3dDevice)
        {
            delete cap;
            return nullptr;
        }

        auto dxgiDevice = cap->d3dDevice.as<IDXGIDevice>();
        winrt::com_ptr<::IInspectable> inspectableDevice;
        hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.get(), inspectableDevice.put());
        if (FAILED(hr) || !inspectableDevice)
        {
            delete cap;
            return nullptr;
        }
        cap->winrtDevice = inspectableDevice.as<wgd11::IDirect3DDevice>();

        auto interop = winrt::get_activation_factory<wgc::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        hr = interop->CreateForWindow(
            hwnd,
            winrt::guid_of<ABI::Windows::Graphics::Capture::IGraphicsCaptureItem>(),
            winrt::put_abi(cap->item));
        if (FAILED(hr) || !cap->item)
        {
            delete cap;
            return nullptr;
        }

        auto itemSize = cap->item.Size();
        if (itemSize.Width <= 0 || itemSize.Height <= 0)
        {
            delete cap;
            return nullptr;
        }
        cap->lastPoolSize = itemSize;

        cap->framePool = wgc::Direct3D11CaptureFramePool::CreateFreeThreaded(
            cap->winrtDevice,
            wgd::DirectXPixelFormat::B8G8R8A8UIntNormalized,
            2,
            itemSize);
        cap->session = cap->framePool.CreateCaptureSession(cap->item);

        try { cap->session.IsCursorCaptureEnabled(false); } catch (...) {}
        try { cap->session.IsBorderRequired(false); } catch (...) {}

        cap->frameArrivedToken = cap->framePool.FrameArrived({ cap, &CaptureSession::OnFrameArrived });
        cap->closedToken = cap->item.Closed([cap](auto const&, auto const&) {
            cap->alive.store(false, std::memory_order_release);
        });

        cap->session.StartCapture();
        return cap;
    }
    catch (...)
    {
        return nullptr;
    }
}

__declspec(dllexport) int __stdcall WgcTryCopyLatestFrame(
    void* handle,
    uint64_t lastFrameSeq,
    int maxWidth,
    uint8_t* dstBuffer,
    int dstBufferBytes,
    int* outWidth,
    int* outHeight,
    uint64_t* outFrameSeq)
{
    if (!handle)
        return -1;

    auto* cap = static_cast<CaptureSession*>(handle);
    if (!cap->alive.load(std::memory_order_acquire) || !IsWindow(cap->hwnd))
        return -1;

    if (maxWidth >= 160)
        cap->desiredMaxWidth.store(maxWidth, std::memory_order_relaxed);

    std::lock_guard<std::mutex> lk(cap->frameMutex);
    if (cap->latestSeq == 0 || cap->latestSeq == lastFrameSeq || cap->latestBgra.empty())
        return 0;

    if (outWidth) *outWidth = cap->latestW;
    if (outHeight) *outHeight = cap->latestH;
    if (outFrameSeq) *outFrameSeq = cap->latestSeq;

    int needed = static_cast<int>(cap->latestBgra.size());
    if (!dstBuffer || dstBufferBytes < needed)
        return 2;

    std::memcpy(dstBuffer, cap->latestBgra.data(), static_cast<size_t>(needed));
    return 1;
}

__declspec(dllexport) void __stdcall WgcStopCapture(void* handle)
{
    if (!handle)
        return;

    auto* cap = static_cast<CaptureSession*>(handle);
    cap->alive.store(false, std::memory_order_release);
    try
    {
        if (cap->framePool)
            cap->framePool.FrameArrived(cap->frameArrivedToken);
        if (cap->item)
            cap->item.Closed(cap->closedToken);
        if (cap->session)
            cap->session.Close();
        if (cap->framePool)
            cap->framePool.Close();
    }
    catch (...)
    {
    }
    // 等待正在执行的 FrameArrived 回调彻底退出后再销毁对象
    {
        std::lock_guard<std::mutex> cbLock(cap->callbackMutex);
    }
    delete cap;
}
}
