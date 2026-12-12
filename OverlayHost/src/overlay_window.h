#pragma once

#include <atomic>
#include <cstdint>
#include <string>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <windows.h>

class D3D11Device;
class CaptureEngine;
class ShaderPipeline;
class IpcServer;

// ---------------------------------------------------------------------------
// Where the overlay sits and how it interacts with the game
// ---------------------------------------------------------------------------

struct OverlayPlacement {
    // Window being captured (window mode). Without an output display, the
    // overlay follows this window's client area.
    HWND         trackHwnd = nullptr;

    // Cover this whole monitor (GDI device name, e.g. "\\.\DISPLAY1").
    std::wstring outputDisplay;

    // Redirect mode: the game was launched onto this (virtual) monitor and is
    // shown only through the overlay. The overlay then accepts clicks (to
    // refocus the game) and confines the cursor to this monitor while the
    // game has focus.
    std::wstring captureDisplay;
};

// ---------------------------------------------------------------------------
// OverlayWindow — borderless topmost overlay with present loop
// ---------------------------------------------------------------------------

class OverlayWindow {
public:
    OverlayWindow(const OverlayPlacement& placement, D3D11Device* d3dDevice,
                  CaptureEngine* capture, ShaderPipeline* pipeline, IpcServer* ipc);
    ~OverlayWindow();

    OverlayWindow(const OverlayWindow&) = delete;
    OverlayWindow& operator=(const OverlayWindow&) = delete;

    // Create the overlay window and swap chain. Returns false on failure.
    bool Create();

    // Run the present loop (blocking). Call from main thread.
    // Exits when Stop() is called, the capture is lost, or IPC disconnects.
    void RunPresentLoop();

    // Signal the present loop to exit (thread-safe).
    void Stop();

    // Show/hide the overlay window.
    void Show();
    void Hide();

    HWND GetHwnd() const;

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam);

    bool IsRedirectMode() const { return !m_placement.captureDisplay.empty(); }

    // Compute where the overlay should be, in screen coordinates.
    bool GetTargetRect(RECT& rect);

    // Move/resize overlay to match the target rect.
    // Returns true if the size changed (swap chain resize needed).
    bool RepositionOverlay();

    // True if the game (or the overlay itself) has keyboard focus.
    bool IsGameFocused();

    // Toggle topmost on focus changes.
    void UpdateTopmost(bool focused);

    // Redirect mode: keep the cursor on the capture monitor while focused.
    void UpdateCursorClip(bool focused);

    // Redirect mode: overlay clicked — focus the game and move the cursor to
    // the matching point on the capture monitor.
    void FocusGame(POINT clientPt);

    // Present a processed frame, letterboxed into the overlay if needed.
    void PresentFrame(ID3D11Texture2D* input);

    // Pump pending Windows messages (non-blocking).
    void PumpMessages();

    // Dependencies (not owned)
    OverlayPlacement m_placement;
    D3D11Device*    m_d3dDevice  = nullptr;
    CaptureEngine*  m_capture    = nullptr;
    ShaderPipeline* m_pipeline   = nullptr;
    IpcServer*      m_ipc        = nullptr;

    // Overlay window
    HWND     m_hwnd       = nullptr;
    ATOM     m_windowClass = 0;
    uint32_t m_width      = 0;
    uint32_t m_height     = 0;

    // Cached monitor geometry (re-resolved periodically by name)
    RECT      m_outputRect{};
    RECT      m_captureRect{};
    HMONITOR  m_captureMonitor = nullptr;
    ULONGLONG m_lastResolve = 0;

    // Area of the overlay the image occupies (client coords), for letterboxing
    // and mapping clicks back to the capture monitor.
    RECT m_imageRect{};

    // Focus / cursor state
    bool m_topmost = false;
    bool m_cursorClipped = false;

    uint64_t m_framesPresented = 0;

    // Present loop control
    std::atomic<bool> m_running{false};
    std::atomic<bool> m_visible{false};
};
