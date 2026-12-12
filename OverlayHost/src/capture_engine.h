#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <thread>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <windows.h>

// WinRT / WGC headers
#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

class IpcServer;

// ---------------------------------------------------------------------------
// CaptureEngine — captures frames from a target window or a whole monitor via
// WGC, falling back to DXGI Desktop Duplication.
//
// Window mode (targetHwnd set): frames are cropped to the window's client area.
// Monitor mode (targetMonitor set): the whole monitor is captured, including
// the cursor. Used when a game has been redirected onto the virtual display,
// which captures exclusive-fullscreen games and survives the game recreating
// its window (common when switching display modes).
// ---------------------------------------------------------------------------

class CaptureEngine {
public:
    CaptureEngine(ID3D11Device* device, HWND targetHwnd, HMONITOR targetMonitor, IpcServer* ipc);
    ~CaptureEngine();

    CaptureEngine(const CaptureEngine&) = delete;
    CaptureEngine& operator=(const CaptureEngine&) = delete;

    // Try WGC first, fallback to DXGI Desktop Duplication.
    // Returns false if both methods fail (sends IPC error code 3).
    bool Start();

    // Stop capture and release resources.
    void Stop();

    // Get the latest captured frame (an engine-owned copy, safe to hold).
    // Returns nullptr if no frame is available yet.
    Microsoft::WRL::ComPtr<ID3D11Texture2D> GetLatestFrame();

    // Event handle signaled when a new frame is available.
    HANDLE GetFrameEvent() const;

    // True if the target window is currently minimized (window mode only).
    bool IsTargetMinimized() const;

    // True if capture has been lost (e.g., target window closed, monitor removed).
    bool IsCaptureLost() const;

private:
    // WGC capture
    bool StartWgc();
    void StopWgc();
    void OnWgcFrameArrived(
        winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool const& sender,
        winrt::Windows::Foundation::IInspectable const& args);

    // DXGI Desktop Duplication fallback
    bool StartDxgiDuplication();
    void StopDxgiDuplication();
    void DxgiCaptureLoop();

    // Window state monitoring thread (window mode only)
    void WindowMonitorLoop();

    // Copy the given region of a captured surface into the engine-owned frame
    // texture and publish it as the latest frame.
    void PublishFrame(ID3D11Texture2D* source, const D3D11_BOX& box);

    // Window mode: the client area of the target, relative to the captured
    // surface's origin (`originX/Y`, in screen coordinates), clamped to
    // `surfaceW` x `surfaceH`. Returns false if the client area is empty.
    bool GetClientCropBox(LONG originX, LONG originY,
                          UINT surfaceW, UINT surfaceH, D3D11_BOX& box) const;

    // Shared state
    ID3D11Device*                                   m_device = nullptr;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext>      m_context;
    HWND                                            m_targetHwnd = nullptr;
    HMONITOR                                        m_targetMonitor = nullptr;
    IpcServer*                                      m_ipc = nullptr;

    // Latest frame (guarded by m_frameMutex)
    std::mutex                                      m_frameMutex;
    Microsoft::WRL::ComPtr<ID3D11Texture2D>         m_latestFrame;

    // Frame event — manual-reset, signaled when a new frame is ready
    HANDLE                                          m_frameEvent = nullptr;

    // Capture state
    std::atomic<bool>                               m_running{false};
    std::atomic<bool>                               m_captureLost{false};
    std::atomic<bool>                               m_targetMinimized{false};

    // WGC objects
    winrt::Windows::Graphics::Capture::GraphicsCaptureItem          m_captureItem{nullptr};
    winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool   m_framePool{nullptr};
    winrt::Windows::Graphics::Capture::GraphicsCaptureSession       m_captureSession{nullptr};
    winrt::event_token                                              m_frameArrivedToken{};
    winrt::event_token                                              m_itemClosedToken{};
    winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice  m_winrtDevice{nullptr};
    winrt::Windows::Graphics::SizeInt32                             m_poolSize{};

    // DXGI Desktop Duplication objects
    Microsoft::WRL::ComPtr<IDXGIOutputDuplication>  m_deskDupl;
    std::thread                                     m_dxgiThread;
    RECT                                            m_dxgiOutputRect{};

    // Window state monitor thread
    std::thread                                     m_monitorThread;
};
