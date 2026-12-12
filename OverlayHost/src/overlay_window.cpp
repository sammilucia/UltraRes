#include "overlay_window.h"
#include "d3d11_device.h"
#include "capture_engine.h"
#include "display_util.h"
#include "shader_pipeline.h"
#include "ipc_server.h"
#include "logger.h"

#include <algorithm>
#include <cmath>
#include <iostream>

#include <dwmapi.h>

using Microsoft::WRL::ComPtr;

static const wchar_t* kWindowClassName = L"UltraResOverlay";

// How often to re-resolve monitor rectangles by device name (topology can
// change under us, e.g. when the primary display is swapped back).
static constexpr ULONGLONG kResolveIntervalMs = 500;

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

static bool IsShellWindow(HWND hwnd)
{
    wchar_t cls[64] = {};
    GetClassNameW(hwnd, cls, 64);
    return wcscmp(cls, L"Progman") == 0 || wcscmp(cls, L"WorkerW") == 0 ||
           wcscmp(cls, L"Shell_TrayWnd") == 0 || wcscmp(cls, L"Shell_SecondaryTrayWnd") == 0;
}

static bool RectContains(const RECT& outer, const RECT& inner)
{
    return inner.left >= outer.left && inner.top >= outer.top &&
           inner.right <= outer.right && inner.bottom <= outer.bottom;
}

// Topmost (in z-order) visible, focusable top-level window on the monitor.
static HWND FindTopWindowOnMonitor(HMONITOR monitor, HWND exclude)
{
    struct Search { HMONITOR monitor; HWND exclude; HWND found; } search{ monitor, exclude, nullptr };

    EnumWindows([](HWND hwnd, LPARAM lp) -> BOOL {
        auto* s = reinterpret_cast<Search*>(lp);
        if (hwnd == s->exclude || !IsWindowVisible(hwnd) || IsIconic(hwnd) || IsShellWindow(hwnd))
            return TRUE;
        if (GetWindowLongW(hwnd, GWL_EXSTYLE) & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE))
            return TRUE;
        BOOL cloaked = FALSE;
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
        if (cloaked)
            return TRUE;
        if (MonitorFromWindow(hwnd, MONITOR_DEFAULTTONULL) != s->monitor)
            return TRUE;
        s->found = hwnd;
        return FALSE;
    }, reinterpret_cast<LPARAM>(&search));

    return search.found;
}

// ---------------------------------------------------------------------------
// Construction / Destruction
// ---------------------------------------------------------------------------

OverlayWindow::OverlayWindow(const OverlayPlacement& placement, D3D11Device* d3dDevice,
                             CaptureEngine* capture, ShaderPipeline* pipeline,
                             IpcServer* ipc)
    : m_placement(placement)
    , m_d3dDevice(d3dDevice)
    , m_capture(capture)
    , m_pipeline(pipeline)
    , m_ipc(ipc)
{
}

OverlayWindow::~OverlayWindow()
{
    Stop();

    if (m_cursorClipped)
        ClipCursor(nullptr);

    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    if (m_windowClass) {
        UnregisterClassW(kWindowClassName, GetModuleHandleW(nullptr));
        m_windowClass = 0;
    }
}

// ---------------------------------------------------------------------------
// WndProc — click-through except in redirect mode, where a click hands focus
// back to the game
// ---------------------------------------------------------------------------

LRESULT CALLBACK OverlayWindow::WndProc(HWND hwnd, UINT msg,
                                         WPARAM wParam, LPARAM lParam)
{
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
    }

    auto* self = reinterpret_cast<OverlayWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (self && self->IsRedirectMode()) {
        switch (msg) {
        case WM_MOUSEACTIVATE:
            return MA_NOACTIVATE;
        case WM_LBUTTONDOWN:
        case WM_RBUTTONDOWN:
        case WM_MBUTTONDOWN:
            self->FocusGame({ static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam)) });
            return 0;
        }
    }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

// ---------------------------------------------------------------------------
// GetTargetRect — output monitor, or the tracked window's client area
// ---------------------------------------------------------------------------

bool OverlayWindow::GetTargetRect(RECT& rect)
{
    ULONGLONG now = GetTickCount64();
    if (now - m_lastResolve >= kResolveIntervalMs || m_lastResolve == 0) {
        m_lastResolve = now;
        if (!m_placement.outputDisplay.empty()) {
            RECT r{};
            if (DisplayUtil::FindMonitorByName(m_placement.outputDisplay, &r))
                m_outputRect = r;
        }
        if (IsRedirectMode()) {
            RECT r{};
            HMONITOR mon = DisplayUtil::FindMonitorByName(m_placement.captureDisplay, &r);
            if (mon) {
                m_captureMonitor = mon;
                m_captureRect = r;
            }
        }
    }

    if (!m_placement.outputDisplay.empty()) {
        rect = m_outputRect;
        return rect.right > rect.left && rect.bottom > rect.top;
    }

    RECT client{};
    if (!GetClientRect(m_placement.trackHwnd, &client))
        return false;
    POINT topLeft = { 0, 0 };
    ClientToScreen(m_placement.trackHwnd, &topLeft);
    rect = { topLeft.x, topLeft.y, topLeft.x + client.right, topLeft.y + client.bottom };
    return client.right > 0 && client.bottom > 0;
}

// ---------------------------------------------------------------------------
// Create — register window class, create overlay window, create swap chain
// ---------------------------------------------------------------------------

bool OverlayWindow::Create()
{
    Logger::Info("Overlay", "Creating overlay window");
    HINSTANCE hInst = GetModuleHandleW(nullptr);

    WNDCLASSEXW wc = {};
    wc.cbSize        = sizeof(wc);
    wc.lpfnWndProc   = WndProc;
    wc.hInstance     = hInst;
    wc.lpszClassName = kWindowClassName;
    wc.hCursor       = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));

    m_windowClass = RegisterClassExW(&wc);
    if (!m_windowClass) {
        Logger::Error("Overlay", "RegisterClassEx failed, error=%lu", GetLastError());
        return false;
    }

    RECT target{};
    if (!GetTargetRect(target)) {
        Logger::Error("Overlay", "Could not determine overlay placement (output display missing "
                                 "or target window has no client area)");
        return false;
    }
    m_width  = static_cast<uint32_t>(target.right - target.left);
    m_height = static_cast<uint32_t>(target.bottom - target.top);

    // WS_EX_NOACTIVATE — never steal focus from the game.
    // WS_EX_TRANSPARENT — click-through, except in redirect mode where the
    //   game isn't under the overlay and a click should refocus it instead.
    // (WS_EX_LAYERED isn't used: it breaks DXGI flip-model presentation.)
    DWORD exStyle = WS_EX_NOACTIVATE;
    if (!IsRedirectMode())
        exStyle |= WS_EX_TRANSPARENT;
    DWORD style = WS_POPUP | WS_VISIBLE;

    Logger::Info("Overlay", "Creating window: %ux%u at (%ld,%ld), exStyle=0x%08lX, redirect=%d",
                 m_width, m_height, target.left, target.top, exStyle, IsRedirectMode() ? 1 : 0);

    m_hwnd = CreateWindowExW(
        exStyle, kWindowClassName, L"UltraRes Overlay", style,
        target.left, target.top, static_cast<int>(m_width), static_cast<int>(m_height),
        nullptr, nullptr, hInst, this);

    if (!m_hwnd) {
        Logger::Error("Overlay", "CreateWindowEx failed, error=%lu", GetLastError());
        return false;
    }

    // Never capture ourselves (a monitor capture of the output display would
    // otherwise feed back into itself)
    if (!SetWindowDisplayAffinity(m_hwnd, WDA_EXCLUDEFROMCAPTURE))
        Logger::Warn("Overlay", "SetWindowDisplayAffinity failed, error=%lu", GetLastError());

    if (!m_d3dDevice->CreateSwapChain(m_hwnd, m_width, m_height)) {
        Logger::Error("Overlay", "Swap chain creation failed");
        if (m_ipc) {
            m_ipc->SendError(IpcErrorCode::SwapChainCreation,
                             "Swap chain creation failed for overlay window");
        }
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
        return false;
    }

    m_visible.store(true);
    m_running.store(true);
    Logger::Info("Overlay", "Overlay window created, hwnd=0x%llX",
                 (unsigned long long)reinterpret_cast<uintptr_t>(m_hwnd));
    return true;
}

// ---------------------------------------------------------------------------
// RunPresentLoop — main rendering loop
// ---------------------------------------------------------------------------

void OverlayWindow::RunPresentLoop()
{
    Logger::Info("Overlay", "Present loop starting");
    HANDLE frameEvent = m_capture->GetFrameEvent();
    bool windowMode = m_placement.trackHwnd != nullptr;

    while (m_running.load()) {
        PumpMessages();

        if (windowMode && !IsWindow(m_placement.trackHwnd)) {
            Logger::Info("Overlay", "Target window destroyed, exiting present loop");
            break;
        }

        if (m_capture->IsCaptureLost()) {
            Logger::Info("Overlay", "Capture lost, exiting present loop");
            break;
        }

        if (m_ipc && m_ipc->IsDisconnected()) {
            Logger::Info("Overlay", "IPC disconnected, exiting present loop");
            break;
        }

        // Hide while the captured window is minimized
        if (m_capture->IsTargetMinimized()) {
            if (m_visible.load())
                Hide();
            UpdateTopmost(false);
            Sleep(50);
            continue;
        }
        if (!m_visible.load())
            Show();

        bool focused = IsGameFocused();
        UpdateTopmost(focused);
        if (IsRedirectMode())
            UpdateCursorClip(focused);

        if (RepositionOverlay()) {
            Logger::Info("Overlay", "Overlay resized to %ux%u", m_width, m_height);
            if (!m_d3dDevice->ResizeSwapChain(m_width, m_height)) {
                Logger::Error("Overlay", "Swap chain resize failed, exiting present loop");
                break;
            }
        }

        // Wait for a new frame from the capture engine (100ms timeout keeps
        // focus/placement tracking responsive when the game isn't drawing)
        DWORD waitResult = WaitForSingleObject(frameEvent, 100);
        if (waitResult != WAIT_OBJECT_0)
            continue;
        ResetEvent(frameEvent);

        ComPtr<ID3D11Texture2D> inputFrame = m_capture->GetLatestFrame();
        if (inputFrame)
            PresentFrame(inputFrame.Get());
    }

    if (m_cursorClipped) {
        ClipCursor(nullptr);
        m_cursorClipped = false;
    }

    Logger::Info("Overlay", "Present loop ended (%llu frames presented)",
                 static_cast<unsigned long long>(m_framesPresented));
    m_running.store(false);
}

// ---------------------------------------------------------------------------
// PresentFrame — scale into the largest aspect-correct rect, black bars around
// ---------------------------------------------------------------------------

void OverlayWindow::PresentFrame(ID3D11Texture2D* input)
{
    D3D11_TEXTURE2D_DESC desc{};
    input->GetDesc(&desc);
    if (desc.Width == 0 || desc.Height == 0 || m_width == 0 || m_height == 0)
        return;

    // Pixel-perfect does its own integer scaling and borders over the full
    // output. Everything else is fitted preserving the source aspect ratio.
    uint32_t imageW = m_width, imageH = m_height;
    if (m_pipeline->GetMode() != ScalingMode::PixelPerfect) {
        double scale = (std::min)(static_cast<double>(m_width) / desc.Width,
                                  static_cast<double>(m_height) / desc.Height);
        imageW = (std::min)(m_width,  static_cast<uint32_t>(std::lround(desc.Width * scale)));
        imageH = (std::min)(m_height, static_cast<uint32_t>(std::lround(desc.Height * scale)));
        imageW = (std::max)(imageW, 1u);
        imageH = (std::max)(imageH, 1u);
    }
    LONG offX = static_cast<LONG>((m_width - imageW) / 2);
    LONG offY = static_cast<LONG>((m_height - imageH) / 2);
    m_imageRect = { offX, offY, offX + static_cast<LONG>(imageW), offY + static_cast<LONG>(imageH) };

    m_pipeline->SetDimensions(desc.Width, desc.Height, imageW, imageH);
    ID3D11Texture2D* outputFrame = m_pipeline->Process(input);
    if (!outputFrame)
        return;

    IDXGISwapChain1* swapChain = m_d3dDevice->GetSwapChain();
    if (!swapChain)
        return;

    ComPtr<ID3D11Texture2D> backBuffer;
    if (FAILED(swapChain->GetBuffer(0, IID_PPV_ARGS(&backBuffer))))
        return;

    ID3D11DeviceContext* ctx = m_d3dDevice->GetContext();
    if (imageW == m_width && imageH == m_height) {
        ctx->CopyResource(backBuffer.Get(), outputFrame);
    } else {
        ComPtr<ID3D11RenderTargetView> rtv;
        if (SUCCEEDED(m_d3dDevice->GetDevice()->CreateRenderTargetView(backBuffer.Get(), nullptr, &rtv))) {
            const float black[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
            ctx->ClearRenderTargetView(rtv.Get(), black);
        }
        ctx->CopySubresourceRegion(backBuffer.Get(), 0, offX, offY, 0, outputFrame, 0, nullptr);
    }

    // Uncapped (vsync off) — future frame rate limiter insertion point
    HRESULT hr = swapChain->Present(0, 0);
    if (SUCCEEDED(hr))
        ++m_framesPresented;
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) {
        Logger::Error("Overlay", "Device lost during Present, hr=0x%08lX", hr);
        m_running.store(false);
    }
}

// ---------------------------------------------------------------------------
// Stop — signal the present loop to exit
// ---------------------------------------------------------------------------

void OverlayWindow::Stop()
{
    Logger::Info("Overlay", "Stop requested");
    m_running.store(false);
}

// ---------------------------------------------------------------------------
// Show / Hide
// ---------------------------------------------------------------------------

void OverlayWindow::Show()
{
    if (m_hwnd) {
        ShowWindow(m_hwnd, SW_SHOWNOACTIVATE);
        m_visible.store(true);
    }
}

void OverlayWindow::Hide()
{
    if (m_hwnd) {
        ShowWindow(m_hwnd, SW_HIDE);
        m_visible.store(false);
    }
}

HWND OverlayWindow::GetHwnd() const
{
    return m_hwnd;
}

// ---------------------------------------------------------------------------
// RepositionOverlay — move/resize overlay to match the target rect
// ---------------------------------------------------------------------------

bool OverlayWindow::RepositionOverlay()
{
    RECT target{};
    if (!GetTargetRect(target))
        return false;

    uint32_t newW = static_cast<uint32_t>(target.right - target.left);
    uint32_t newH = static_cast<uint32_t>(target.bottom - target.top);

    RECT current{};
    GetWindowRect(m_hwnd, &current);
    bool sizeChanged = (newW != m_width || newH != m_height);
    if (!sizeChanged && current.left == target.left && current.top == target.top)
        return false;

    m_width  = newW;
    m_height = newH;
    SetWindowPos(m_hwnd, nullptr, target.left, target.top,
                 static_cast<int>(m_width), static_cast<int>(m_height),
                 SWP_NOACTIVATE | SWP_NOZORDER);
    return sizeChanged;
}

// ---------------------------------------------------------------------------
// Focus tracking
// ---------------------------------------------------------------------------

bool OverlayWindow::IsGameFocused()
{
    HWND foreground = GetForegroundWindow();
    if (!foreground)
        return false;
    if (foreground == m_hwnd)
        return true;

    if (IsRedirectMode()) {
        // Anything on the virtual display is part of the game's world (the
        // game, its launcher, or a Start menu that opened there).
        return m_captureMonitor && !IsShellWindow(foreground) &&
               MonitorFromWindow(foreground, MONITOR_DEFAULTTONULL) == m_captureMonitor;
    }
    return foreground == m_placement.trackHwnd;
}

void OverlayWindow::UpdateTopmost(bool focused)
{
    if (focused == m_topmost)
        return;
    m_topmost = focused;

    if (focused) {
        SetWindowPos(m_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    } else {
        // Dropping topmost puts us above every non-topmost window, which would
        // cover the app the user just switched to — so tuck in behind it.
        SetWindowPos(m_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        HWND foreground = GetForegroundWindow();
        if (foreground && foreground != m_hwnd) {
            SetWindowPos(m_hwnd, foreground, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }
}

// ---------------------------------------------------------------------------
// UpdateCursorClip — while the game is focused, keep the cursor on the
// virtual display (where the game can receive it). Respect a tighter clip
// the game set itself.
// ---------------------------------------------------------------------------

void OverlayWindow::UpdateCursorClip(bool focused)
{
    if (!m_captureMonitor)
        return;

    RECT current{};
    GetClipCursor(&current);

    if (focused) {
        if (!RectContains(m_captureRect, current)) {
            ClipCursor(&m_captureRect);
            if (!m_cursorClipped)
                Logger::Info("Overlay", "Game focused, confining cursor to virtual display");
            m_cursorClipped = true;
        }
        return;
    }

    if (!m_cursorClipped)
        return;
    m_cursorClipped = false;
    if (EqualRect(&current, &m_captureRect))
        ClipCursor(nullptr);

    // Bring the cursor back somewhere visible
    POINT cursor{};
    GetCursorPos(&cursor);
    if (PtInRect(&m_captureRect, cursor) && m_outputRect.right > m_outputRect.left) {
        SetCursorPos((m_outputRect.left + m_outputRect.right) / 2,
                     (m_outputRect.top + m_outputRect.bottom) / 2);
    }
    Logger::Info("Overlay", "Game lost focus, cursor released");
}

// ---------------------------------------------------------------------------
// FocusGame — overlay clicked in redirect mode
// ---------------------------------------------------------------------------

void OverlayWindow::FocusGame(POINT clientPt)
{
    if (!m_captureMonitor)
        return;

    HWND game = FindTopWindowOnMonitor(m_captureMonitor, m_hwnd);
    if (game) {
        // We just received the click, so the foreground lock allows this
        SetForegroundWindow(game);
        Logger::Info("Overlay", "Overlay clicked, focusing 0x%llX",
                     (unsigned long long)reinterpret_cast<uintptr_t>(game));
    }

    // Map the click from the displayed image back onto the virtual display
    LONG imgW = m_imageRect.right - m_imageRect.left;
    LONG imgH = m_imageRect.bottom - m_imageRect.top;
    if (imgW > 0 && imgH > 0) {
        LONG capW = m_captureRect.right - m_captureRect.left;
        LONG capH = m_captureRect.bottom - m_captureRect.top;
        LONG x = std::clamp(clientPt.x - m_imageRect.left, 0L, imgW - 1);
        LONG y = std::clamp(clientPt.y - m_imageRect.top, 0L, imgH - 1);
        SetCursorPos(m_captureRect.left + MulDiv(x, capW, imgW),
                     m_captureRect.top + MulDiv(y, capH, imgH));
    }
}

// ---------------------------------------------------------------------------
// PumpMessages — process pending Windows messages without blocking
// ---------------------------------------------------------------------------

void OverlayWindow::PumpMessages()
{
    MSG msg;
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}
