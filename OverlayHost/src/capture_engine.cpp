#include "capture_engine.h"
#include "ipc_server.h"
#include "logger.h"

#include <algorithm>
#include <iostream>

#include <dwmapi.h>

// WinRT interop for creating capture items from HWNDs / HMONITORs
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

using Microsoft::WRL::ComPtr;
namespace winrt_capture = winrt::Windows::Graphics::Capture;
namespace winrt_dx      = winrt::Windows::Graphics::DirectX;
namespace winrt_d3d     = winrt::Windows::Graphics::DirectX::Direct3D11;

static constexpr auto kPixelFormat = winrt_dx::DirectXPixelFormat::B8G8R8A8UIntNormalized;
static constexpr int32_t kPoolBuffers = 2;

// ---------------------------------------------------------------------------
// Helper: wrap a raw ID3D11Device in a WinRT IDirect3DDevice
// ---------------------------------------------------------------------------

static winrt_d3d::IDirect3DDevice CreateWinRTDevice(ID3D11Device* d3dDevice)
{
    ComPtr<IDXGIDevice> dxgiDevice;
    HRESULT hr = d3dDevice->QueryInterface(IID_PPV_ARGS(&dxgiDevice));
    if (FAILED(hr))
        return nullptr;

    winrt::com_ptr<::IInspectable> inspectable;
    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.Get(), inspectable.put());
    if (FAILED(hr))
        return nullptr;

    return inspectable.as<winrt_d3d::IDirect3DDevice>();
}

// ---------------------------------------------------------------------------
// Helper: extract ID3D11Texture2D from a WinRT IDirect3DSurface
// ---------------------------------------------------------------------------

static ComPtr<ID3D11Texture2D> GetTextureFromSurface(
    winrt_d3d::IDirect3DSurface const& surface)
{
    auto interop = surface.as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
    ComPtr<ID3D11Texture2D> texture;
    HRESULT hr = interop->GetInterface(IID_PPV_ARGS(&texture));
    if (FAILED(hr))
        return nullptr;
    return texture;
}

// ---------------------------------------------------------------------------
// Construction / Destruction
// ---------------------------------------------------------------------------

CaptureEngine::CaptureEngine(ID3D11Device* device, HWND targetHwnd, HMONITOR targetMonitor,
                             IpcServer* ipc)
    : m_device(device)
    , m_targetHwnd(targetHwnd)
    , m_targetMonitor(targetMonitor)
    , m_ipc(ipc)
{
    m_device->GetImmediateContext(m_context.ReleaseAndGetAddressOf());
    m_frameEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr); // manual-reset
}

CaptureEngine::~CaptureEngine()
{
    Stop();
    if (m_frameEvent) {
        CloseHandle(m_frameEvent);
        m_frameEvent = nullptr;
    }
}

// ---------------------------------------------------------------------------
// Start — try WGC, then DXGI DD fallback
// ---------------------------------------------------------------------------

bool CaptureEngine::Start()
{
    if (m_targetMonitor) {
        Logger::Info("Capture", "Starting monitor capture for HMONITOR=0x%llX",
                     (unsigned long long)reinterpret_cast<uintptr_t>(m_targetMonitor));
    } else {
        if (!IsWindow(m_targetHwnd)) {
            Logger::Error("Capture", "Target HWND 0x%llX is not a valid window",
                          (unsigned long long)reinterpret_cast<uintptr_t>(m_targetHwnd));
            std::cerr << "CaptureEngine: target HWND is not a valid window\n";
            return false;
        }
        Logger::Info("Capture", "Starting window capture for HWND=0x%llX",
                     (unsigned long long)reinterpret_cast<uintptr_t>(m_targetHwnd));
    }
    m_running.store(true);

    // Try WGC first. A WGC failure is not reported to the app unless the
    // fallback also fails — the app treats STATUS_ERROR as fatal.
    Logger::Info("Capture", "Attempting Windows Graphics Capture (WGC)...");
    if (StartWgc()) {
        Logger::Info("Capture", "WGC initialized successfully");
        std::cout << "CaptureEngine: using Windows Graphics Capture\n";
    } else {
        Logger::Info("Capture", "WGC failed, trying DXGI Desktop Duplication fallback");
        if (StartDxgiDuplication()) {
            Logger::Info("Capture", "DXGI Desktop Duplication initialized successfully");
            std::cout << "CaptureEngine: using DXGI Desktop Duplication fallback\n";
        } else {
            Logger::Error("Capture", "Both WGC and DXGI DD failed — cannot capture");
            if (m_ipc) {
                m_ipc->SendError(IpcErrorCode::BothCaptureFailed,
                                 "All capture methods failed");
            }
            m_running.store(false);
            return false;
        }
    }

    // Window mode: watch for minimize / destroy
    if (!m_targetMonitor) {
        m_monitorThread = std::thread(&CaptureEngine::WindowMonitorLoop, this);
        Logger::Info("Capture", "Window monitor thread started");
    }

    return true;
}

// ---------------------------------------------------------------------------
// Stop — tear down everything
// ---------------------------------------------------------------------------

void CaptureEngine::Stop()
{
    Logger::Info("Capture", "Stopping capture engine");
    m_running.store(false);

    StopWgc();
    StopDxgiDuplication();

    if (m_monitorThread.joinable())
        m_monitorThread.join();

    // Clear latest frame
    {
        std::lock_guard<std::mutex> lock(m_frameMutex);
        m_latestFrame.Reset();
    }
}

// ---------------------------------------------------------------------------
// GetLatestFrame — thread-safe access to the most recent texture
// ---------------------------------------------------------------------------

ComPtr<ID3D11Texture2D> CaptureEngine::GetLatestFrame()
{
    std::lock_guard<std::mutex> lock(m_frameMutex);
    return m_latestFrame;
}

// ---------------------------------------------------------------------------
// GetFrameEvent / IsTargetMinimized / IsCaptureLost
// ---------------------------------------------------------------------------

HANDLE CaptureEngine::GetFrameEvent() const
{
    return m_frameEvent;
}

bool CaptureEngine::IsTargetMinimized() const
{
    return m_targetMinimized.load();
}

bool CaptureEngine::IsCaptureLost() const
{
    return m_captureLost.load();
}

// ---------------------------------------------------------------------------
// PublishFrame — copy into an engine-owned texture so the capture surface can
// be returned to its pool immediately. All context access is serialized by
// ID3D11Multithread protection (enabled in D3D11Device::Init), and the GPU
// executes the copy and the pipeline's reads in submission order.
// ---------------------------------------------------------------------------

void CaptureEngine::PublishFrame(ID3D11Texture2D* source, const D3D11_BOX& box)
{
    UINT w = box.right - box.left;
    UINT h = box.bottom - box.top;
    if (w == 0 || h == 0)
        return;

    ComPtr<ID3D11Texture2D> target;
    {
        std::lock_guard<std::mutex> lock(m_frameMutex);
        target = m_latestFrame;
    }

    D3D11_TEXTURE2D_DESC desc{};
    if (target)
        target->GetDesc(&desc);

    if (!target || desc.Width != w || desc.Height != h) {
        D3D11_TEXTURE2D_DESC newDesc{};
        newDesc.Width      = w;
        newDesc.Height     = h;
        newDesc.MipLevels  = 1;
        newDesc.ArraySize  = 1;
        newDesc.Format     = DXGI_FORMAT_B8G8R8A8_UNORM;
        newDesc.SampleDesc = { 1, 0 };
        newDesc.Usage      = D3D11_USAGE_DEFAULT;
        newDesc.BindFlags  = D3D11_BIND_SHADER_RESOURCE;

        target.Reset();
        HRESULT hr = m_device->CreateTexture2D(&newDesc, nullptr, &target);
        if (FAILED(hr)) {
            Logger::HResult("Capture", "CreateTexture2D (frame copy)", hr);
            return;
        }
        Logger::Info("Capture", "Capture frame size is now %ux%u", w, h);
    }

    m_context->CopySubresourceRegion(target.Get(), 0, 0, 0, 0, source, 0, &box);

    {
        std::lock_guard<std::mutex> lock(m_frameMutex);
        m_latestFrame = target;
    }
    SetEvent(m_frameEvent);
}

// ---------------------------------------------------------------------------
// GetClientCropBox — window mode: map the target's client area into the
// captured surface
// ---------------------------------------------------------------------------

bool CaptureEngine::GetClientCropBox(LONG originX, LONG originY,
                                     UINT surfaceW, UINT surfaceH, D3D11_BOX& box) const
{
    RECT client{};
    if (!GetClientRect(m_targetHwnd, &client))
        return false;

    POINT topLeft = { 0, 0 };
    ClientToScreen(m_targetHwnd, &topLeft);

    LONG left   = (std::max)(0L, topLeft.x - originX);
    LONG top    = (std::max)(0L, topLeft.y - originY);
    LONG right  = (std::min)(static_cast<LONG>(surfaceW), left + client.right);
    LONG bottom = (std::min)(static_cast<LONG>(surfaceH), top + client.bottom);
    if (right <= left || bottom <= top)
        return false;

    box = { static_cast<UINT>(left), static_cast<UINT>(top), 0,
            static_cast<UINT>(right), static_cast<UINT>(bottom), 1 };
    return true;
}

// ===========================================================================
// WGC Capture Implementation
// ===========================================================================

bool CaptureEngine::StartWgc()
{
    try {
        // Check WGC availability (requires Windows 10 1903+)
        if (!winrt_capture::GraphicsCaptureSession::IsSupported()) {
            Logger::Warn("Capture", "WGC: not supported on this OS version");
            return false;
        }

        m_winrtDevice = CreateWinRTDevice(m_device);
        if (!m_winrtDevice) {
            Logger::Error("Capture", "WGC: failed to create WinRT device wrapper");
            return false;
        }

        auto interopFactory = winrt::get_activation_factory<
            winrt_capture::GraphicsCaptureItem,
            IGraphicsCaptureItemInterop>();

        winrt_capture::GraphicsCaptureItem item{nullptr};
        HRESULT hr = m_targetMonitor
            ? interopFactory->CreateForMonitor(
                  m_targetMonitor,
                  winrt::guid_of<winrt_capture::GraphicsCaptureItem>(),
                  winrt::put_abi(item))
            : interopFactory->CreateForWindow(
                  m_targetHwnd,
                  winrt::guid_of<winrt_capture::GraphicsCaptureItem>(),
                  winrt::put_abi(item));

        if (FAILED(hr) || !item) {
            Logger::Error("Capture", "WGC: CreateFor%s failed, hr=0x%08lX",
                          m_targetMonitor ? "Monitor" : "Window", hr);
            return false;
        }
        m_captureItem = item;

        // Window closed / monitor removed
        m_itemClosedToken = m_captureItem.Closed([this](auto&&, auto&&) {
            Logger::Warn("Capture", "WGC: capture item closed");
            m_captureLost.store(true);
        });

        m_poolSize = m_captureItem.Size();
        Logger::Info("Capture", "WGC: capture item size: %dx%d", m_poolSize.Width, m_poolSize.Height);

        // Free-threaded frame pool (frames arrive on a worker thread)
        m_framePool = winrt_capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
            m_winrtDevice, kPixelFormat, kPoolBuffers, m_poolSize);

        m_frameArrivedToken = m_framePool.FrameArrived(
            { this, &CaptureEngine::OnWgcFrameArrived });

        m_captureSession = m_framePool.CreateCaptureSession(m_captureItem);
        m_captureSession.IsBorderRequired(false);
        // Window mode: the game draws its own cursor (or none) in its window.
        // Monitor mode: the cursor lives on the virtual display, which nobody
        // can see, so it must be composited into the captured image.
        m_captureSession.IsCursorCaptureEnabled(m_targetMonitor != nullptr);
        m_captureSession.StartCapture();

        Logger::Info("Capture", "WGC: capture session started");
        return true;
    }
    catch (winrt::hresult_error const& ex) {
        Logger::Error("Capture", "WGC: init failed: %s", winrt::to_string(ex.message()).c_str());
        std::cerr << "CaptureEngine: WGC init failed: "
                  << winrt::to_string(ex.message()) << "\n";
        StopWgc();
        return false;
    }
    catch (...) {
        Logger::Error("Capture", "WGC: init failed with unknown exception");
        std::cerr << "CaptureEngine: WGC init failed with unknown exception\n";
        StopWgc();
        return false;
    }
}

void CaptureEngine::StopWgc()
{
    try {
        if (m_captureSession) {
            m_captureSession.Close();
            m_captureSession = nullptr;
        }
        if (m_framePool) {
            m_framePool.FrameArrived(m_frameArrivedToken);
            m_framePool.Close();
            m_framePool = nullptr;
        }
        if (m_captureItem) {
            m_captureItem.Closed(m_itemClosedToken);
            m_captureItem = nullptr;
        }
        m_winrtDevice = nullptr;
    }
    catch (...) {
        // Best-effort cleanup
    }
}

void CaptureEngine::OnWgcFrameArrived(
    winrt_capture::Direct3D11CaptureFramePool const& sender,
    winrt::Windows::Foundation::IInspectable const& /*args*/)
{
    try {
        auto frame = sender.TryGetNextFrame();
        if (!frame || m_targetMinimized.load())
            return;

        // The game changed resolution (or the window was resized): recreate the
        // pool at the new size. This frame is clipped to the old size, so drop it.
        auto contentSize = frame.ContentSize();
        if (contentSize.Width != m_poolSize.Width || contentSize.Height != m_poolSize.Height) {
            Logger::Info("Capture", "WGC: content size changed %dx%d -> %dx%d, recreating pool",
                         m_poolSize.Width, m_poolSize.Height, contentSize.Width, contentSize.Height);
            m_poolSize = contentSize;
            sender.Recreate(m_winrtDevice, kPixelFormat, kPoolBuffers, contentSize);
            return;
        }

        auto texture = GetTextureFromSurface(frame.Surface());
        if (!texture)
            return;

        UINT w = static_cast<UINT>(contentSize.Width);
        UINT h = static_cast<UINT>(contentSize.Height);
        D3D11_BOX box = { 0, 0, 0, w, h, 1 };

        if (!m_targetMonitor) {
            // Window captures include the non-client frame; the surface origin
            // is the window's extended frame bounds.
            RECT frameBounds{};
            if (FAILED(DwmGetWindowAttribute(m_targetHwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                                             &frameBounds, sizeof(frameBounds)))) {
                GetWindowRect(m_targetHwnd, &frameBounds);
            }
            if (!GetClientCropBox(frameBounds.left, frameBounds.top, w, h, box))
                return;
        }

        PublishFrame(texture.Get(), box);
    }
    catch (winrt::hresult_error const& ex) {
        Logger::Error("Capture", "WGC: frame error: %s", winrt::to_string(ex.message()).c_str());
        std::cerr << "CaptureEngine: WGC frame error: "
                  << winrt::to_string(ex.message()) << "\n";
        m_captureLost.store(true);
    }
}

// ===========================================================================
// DXGI Desktop Duplication Fallback
// ===========================================================================

bool CaptureEngine::StartDxgiDuplication()
{
    Logger::Info("Capture", "DXGI DD: initializing Desktop Duplication");

    ComPtr<IDXGIDevice> dxgiDevice;
    HRESULT hr = m_device->QueryInterface(IID_PPV_ARGS(&dxgiDevice));
    if (FAILED(hr))
        return false;

    ComPtr<IDXGIAdapter> adapter;
    hr = dxgiDevice->GetAdapter(&adapter);
    if (FAILED(hr))
        return false;

    // Find the output for the target monitor (or the monitor holding the window)
    HMONITOR targetMonitor = m_targetMonitor
        ? m_targetMonitor
        : MonitorFromWindow(m_targetHwnd, MONITOR_DEFAULTTONEAREST);
    ComPtr<IDXGIOutput> targetOutput;

    for (UINT i = 0; ; ++i) {
        ComPtr<IDXGIOutput> output;
        hr = adapter->EnumOutputs(i, &output);
        if (FAILED(hr))
            break;

        DXGI_OUTPUT_DESC desc{};
        output->GetDesc(&desc);
        if (desc.Monitor == targetMonitor) {
            targetOutput = output;
            m_dxgiOutputRect = desc.DesktopCoordinates;
            break;
        }
    }

    if (!targetOutput) {
        Logger::Error("Capture", "DXGI DD: target monitor is not an output of the render adapter");
        return false;
    }

    ComPtr<IDXGIOutput1> output1;
    hr = targetOutput.As(&output1);
    if (FAILED(hr))
        return false;

    hr = output1->DuplicateOutput(m_device, m_deskDupl.ReleaseAndGetAddressOf());
    if (FAILED(hr)) {
        Logger::HResult("Capture", "DXGI DD: DuplicateOutput", hr);
        return false;
    }

    m_dxgiThread = std::thread(&CaptureEngine::DxgiCaptureLoop, this);
    return true;
}

void CaptureEngine::StopDxgiDuplication()
{
    if (m_dxgiThread.joinable())
        m_dxgiThread.join();

    m_deskDupl.Reset();
}

void CaptureEngine::DxgiCaptureLoop()
{
    Logger::Info("Capture", "DXGI DD: capture loop started");
    while (m_running.load()) {
        if (m_targetMinimized.load()) {
            Sleep(50);
            continue;
        }

        DXGI_OUTDUPL_FRAME_INFO frameInfo{};
        ComPtr<IDXGIResource> desktopResource;

        HRESULT hr = m_deskDupl->AcquireNextFrame(16, &frameInfo, &desktopResource);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
            continue;

        if (FAILED(hr)) {
            if (hr == DXGI_ERROR_ACCESS_LOST) {
                Logger::Error("Capture", "DXGI DD: access lost, capture ending");
                m_captureLost.store(true);
                break;
            }
            continue;
        }

        if (frameInfo.LastPresentTime.QuadPart != 0) {
            ComPtr<ID3D11Texture2D> desktopTex;
            if (SUCCEEDED(desktopResource.As(&desktopTex))) {
                D3D11_TEXTURE2D_DESC desc{};
                desktopTex->GetDesc(&desc);
                D3D11_BOX box = { 0, 0, 0, desc.Width, desc.Height, 1 };

                bool haveBox = m_targetMonitor ||
                    GetClientCropBox(m_dxgiOutputRect.left, m_dxgiOutputRect.top,
                                     desc.Width, desc.Height, box);
                if (haveBox)
                    PublishFrame(desktopTex.Get(), box);
            }
        }

        m_deskDupl->ReleaseFrame();
    }
    Logger::Info("Capture", "DXGI DD: capture loop ended");
}

// ===========================================================================
// Window State Monitoring (window mode only)
// ===========================================================================

void CaptureEngine::WindowMonitorLoop()
{
    Logger::Info("Capture", "Window monitor loop started");
    bool wasMinimized = false;

    while (m_running.load()) {
        if (!IsWindow(m_targetHwnd)) {
            Logger::Error("Capture", "Target window destroyed, capture lost");
            m_captureLost.store(true);
            if (m_ipc)
                m_ipc->SendCaptureLost();
            break;
        }

        bool minimized = IsIconic(m_targetHwnd) != 0;

        if (minimized && !wasMinimized) {
            m_targetMinimized.store(true);
            ResetEvent(m_frameEvent);
            Logger::Info("Capture", "Target window minimized, pausing capture");
        }
        else if (!minimized && wasMinimized) {
            // The WGC pool resizes itself on the next frame if needed
            m_targetMinimized.store(false);
            Logger::Info("Capture", "Target window restored, resuming capture");
        }

        wasMinimized = minimized;
        Sleep(100);
    }
    Logger::Info("Capture", "Window monitor loop ended");
}
