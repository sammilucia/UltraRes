#include <atomic>
#include <cstdlib>
#include <iostream>
#include <memory>
#include <string>
#include <windows.h>

#include <winrt/base.h>

#include "logger.h"
#include "display_util.h"
#include "ipc_server.h"
#include "d3d11_device.h"
#include "capture_engine.h"
#include "shader_pipeline.h"
#include "overlay_window.h"

// ---------------------------------------------------------------------------
// Config struct holding parsed CLI arguments
// ---------------------------------------------------------------------------

struct ScalingConfig {
    HWND          hwnd       = nullptr;  // window to capture (window mode)
    ScalingMode   mode       = ScalingMode::Downscale;
    ScalingFactor factor     = ScalingFactor::None;
    int           sharpen    = 50;   // 0-100
    std::string   pipeName;
    std::wstring  captureDisplay;    // monitor to capture instead of a window (redirect mode)
    std::wstring  outputDisplay;     // monitor the overlay covers (empty = follow --hwnd)
};

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

static const char* scalingModeToString(ScalingMode m) {
    switch (m) {
        case ScalingMode::Downscale:    return "downscale";
        case ScalingMode::Fsr1:         return "fsr1";
        case ScalingMode::LanczosUp:    return "lanczos-up";
        case ScalingMode::PixelPerfect: return "pixel-perfect";
    }
    return "unknown";
}

static const char* scalingFactorToString(ScalingFactor f) {
    switch (f) {
        case ScalingFactor::None:      return "(none)";
        case ScalingFactor::Area178x:  return "1.78a";
        case ScalingFactor::Area225x:  return "2.25a";
        case ScalingFactor::Area400x:  return "4.0a";
    }
    return "unknown";
}

// ---------------------------------------------------------------------------
// Parsing helpers
// ---------------------------------------------------------------------------

static bool parseHwnd(const std::string& str, HWND& out) {
    // Accept hex with or without 0x prefix
    char* end = nullptr;
    unsigned long long val = std::strtoull(str.c_str(), &end, 16);
    if (end == str.c_str() || *end != '\0') {
        return false;
    }
    out = reinterpret_cast<HWND>(static_cast<uintptr_t>(val));
    return out != nullptr;
}

static bool parseMode(const std::string& str, ScalingMode& out) {
    if (str == "downscale")      { out = ScalingMode::Downscale;    return true; }
    if (str == "fsr1")           { out = ScalingMode::Fsr1;         return true; }
    if (str == "lanczos-up")     { out = ScalingMode::LanczosUp;    return true; }
    if (str == "pixel-perfect")  { out = ScalingMode::PixelPerfect; return true; }
    return false;
}

static bool parseFactor(const std::string& str, ScalingFactor& out) {
    if (str == "1.78a") { out = ScalingFactor::Area178x;  return true; }
    if (str == "2.25a") { out = ScalingFactor::Area225x;  return true; }
    if (str == "4.0a")  { out = ScalingFactor::Area400x;  return true; }
    return false;
}

static bool parseSharpen(const std::string& str, int& out) {
    char* end = nullptr;
    long val = std::strtol(str.c_str(), &end, 10);
    if (end == str.c_str() || *end != '\0') {
        return false;
    }
    if (val < 0 || val > 100) {
        return false;
    }
    out = static_cast<int>(val);
    return true;
}

// ---------------------------------------------------------------------------
// main
// ---------------------------------------------------------------------------

static int Fail(const char* message) {
    Logger::Error("Main", "%s", message);
    std::cerr << "Error: " << message << "\n";
    Logger::Shutdown();
    return 1;
}

int main(int argc, char* argv[]) {
    // Physical pixels everywhere: monitor rects, client rects and capture
    // sizes must agree on scaled (non-100%) displays.
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    winrt::init_apartment(winrt::apartment_type::multi_threaded);

    Logger::Init();
    Logger::Info("Main", "OverlayHost starting, argc=%d", argc);

    std::string hwndStr, modeStr, factorStr, sharpenStr, pipeStr;
    std::string captureDisplayStr, outputDisplayStr;

    // Parse key-value pairs from argv
    for (int i = 1; i < argc; ++i) {
        std::string arg = argv[i];
        Logger::Info("Main", "  argv[%d] = %s", i, arg.c_str());
        if (arg == "--hwnd" && i + 1 < argc)                 { hwndStr           = argv[++i]; }
        else if (arg == "--mode" && i + 1 < argc)            { modeStr           = argv[++i]; }
        else if (arg == "--factor" && i + 1 < argc)          { factorStr         = argv[++i]; }
        else if (arg == "--sharpen" && i + 1 < argc)         { sharpenStr        = argv[++i]; }
        else if (arg == "--pipe" && i + 1 < argc)            { pipeStr           = argv[++i]; }
        else if (arg == "--capture-display" && i + 1 < argc) { captureDisplayStr = argv[++i]; }
        else if (arg == "--output-display" && i + 1 < argc)  { outputDisplayStr  = argv[++i]; }
        else {
            Logger::Error("Main", "Unknown or incomplete argument: %s", arg.c_str());
            std::cerr << "Error: unknown or incomplete argument: " << arg << "\n";
            Logger::Shutdown();
            return 1;
        }
    }

    // --- Required arguments ---
    if (hwndStr.empty() && captureDisplayStr.empty())
        return Fail("--hwnd or --capture-display is required");
    if (modeStr.empty())
        return Fail("--mode is required (downscale|fsr1|lanczos-up|pixel-perfect)");
    if (pipeStr.empty())
        return Fail("--pipe is required (named pipe name for IPC)");

    // --- Parse & validate ---
    ScalingConfig cfg;

    if (!hwndStr.empty() && !parseHwnd(hwndStr, cfg.hwnd))
        return Fail("invalid --hwnd value (expected hex, e.g. 0x001A0B2C)");

    if (!parseMode(modeStr, cfg.mode))
        return Fail("invalid --mode (expected: downscale, fsr1, lanczos-up, pixel-perfect)");

    // --factor: informational (the app sizes the virtual display); validated if given
    if (!factorStr.empty() && !parseFactor(factorStr, cfg.factor))
        return Fail("invalid --factor (expected: 1.78a, 2.25a, 4.0a)");

    if (!sharpenStr.empty() && !parseSharpen(sharpenStr, cfg.sharpen))
        return Fail("invalid --sharpen (expected integer 0-100)");

    cfg.pipeName       = pipeStr;
    cfg.captureDisplay = DisplayUtil::Widen(captureDisplayStr);
    cfg.outputDisplay  = DisplayUtil::Widen(outputDisplayStr);

    HMONITOR captureMonitor = nullptr;
    if (!cfg.captureDisplay.empty()) {
        captureMonitor = DisplayUtil::FindMonitorByName(cfg.captureDisplay);
        if (!captureMonitor)
            return Fail("--capture-display does not name an active display");
    }
    if (!cfg.outputDisplay.empty() && !DisplayUtil::FindMonitorByName(cfg.outputDisplay))
        return Fail("--output-display does not name an active display");
    if (cfg.outputDisplay.empty() && !cfg.hwnd)
        return Fail("--output-display is required with --capture-display");

    // --- Debug output ---
    Logger::Info("Main", "Configuration parsed:");
    Logger::Info("Main", "  hwnd:     0x%llX", (unsigned long long)reinterpret_cast<uintptr_t>(cfg.hwnd));
    Logger::Info("Main", "  mode:     %s", scalingModeToString(cfg.mode));
    Logger::Info("Main", "  factor:   %s", scalingFactorToString(cfg.factor));
    Logger::Info("Main", "  sharpen:  %d", cfg.sharpen);
    Logger::Info("Main", "  pipe:     %s", cfg.pipeName.c_str());
    Logger::Info("Main", "  capture:  %s", captureDisplayStr.empty() ? "(window)" : captureDisplayStr.c_str());
    Logger::Info("Main", "  output:   %s", outputDisplayStr.empty() ? "(follow window)" : outputDisplayStr.c_str());

    // -----------------------------------------------------------------------
    // Component initialization (order matters)
    // -----------------------------------------------------------------------

    // Shared state for the IPC command handler (runs on the IPC read thread)
    std::atomic<OverlayWindow*>  overlayPtr{nullptr};
    std::atomic<ShaderPipeline*> pipelinePtr{nullptr};

    // 1. Create IPC server with command handler
    Logger::Info("Main", "Step 1: Creating IPC server (pipe=%s)", cfg.pipeName.c_str());
    auto ipcServer = std::make_unique<IpcServer>(cfg.pipeName,
        [&](const IpcMessage& msg) {
            switch (msg.type) {
                case IpcMessageType::CmdShutdown:
                    std::cout << "IPC: received CMD_SHUTDOWN\n";
                    if (auto* overlay = overlayPtr.load())
                        overlay->Stop();
                    break;

                case IpcMessageType::CmdUpdateParams:
                    // Payload: 1 byte sharpen percent
                    if (auto* pipeline = pipelinePtr.load(); pipeline && !msg.payload.empty()) {
                        int newSharpen = static_cast<int>(msg.payload[0]);
                        std::cout << "IPC: received CMD_UPDATE_PARAMS, sharpen="
                                  << newSharpen << "\n";
                        pipeline->SetSharpenPercent(newSharpen);
                    }
                    break;

                default:
                    std::cerr << "IPC: unknown command type 0x"
                              << std::hex << static_cast<uint16_t>(msg.type)
                              << std::dec << "\n";
                    break;
            }
        });

    // 2. Create D3D11 device
    Logger::Info("Main", "Step 2: Creating D3D11 device");
    auto d3dDevice = std::make_unique<D3D11Device>();
    if (!d3dDevice->Init(ipcServer.get())) {
        Logger::Error("Main", "D3D11 device initialization failed");
        std::cerr << "Fatal: D3D11 device initialization failed\n";
        Logger::Shutdown();
        return 1;
    }
    Logger::Info("Main", "Step 2: D3D11 device created successfully");

    // 3. Start IPC server (blocks until C# client connects)
    Logger::Info("Main", "Step 3: Starting IPC server, waiting for client connection...");
    if (!ipcServer->Start()) {
        Logger::Error("Main", "IPC server failed to start");
        Logger::Shutdown();
        return 1;
    }
    Logger::Info("Main", "Step 3: IPC client connected");

    // 4. Create and start capture engine
    Logger::Info("Main", "Step 4: Creating capture engine");
    auto capture = std::make_unique<CaptureEngine>(
        d3dDevice->GetDevice(), captureMonitor ? nullptr : cfg.hwnd, captureMonitor, ipcServer.get());
    if (!capture->Start()) {
        Logger::Error("Main", "Capture engine failed to start");
        ipcServer->SendShuttingDown();
        Logger::Shutdown();
        return 1;
    }

    // 5. Create shader pipeline. Sizes are set per frame from the captured
    //    frame and the overlay, so game resolution changes are picked up live.
    Logger::Info("Main", "Step 5: Creating shader pipeline");
    auto pipeline = std::make_unique<ShaderPipeline>(
        d3dDevice->GetDevice(), d3dDevice->GetContext(), ipcServer.get());
    if (!pipeline->Init()) {
        Logger::Error("Main", "Shader pipeline initialization failed");
        capture->Stop();
        ipcServer->SendShuttingDown();
        Logger::Shutdown();
        return 1;
    }
    pipeline->Configure(cfg.mode, cfg.factor, cfg.sharpen, 0, 0, 0, 0);
    pipelinePtr = pipeline.get();

    // 6. Create overlay window
    Logger::Info("Main", "Step 6: Creating overlay window");
    OverlayPlacement placement;
    placement.trackHwnd      = captureMonitor ? nullptr : cfg.hwnd;
    placement.outputDisplay  = cfg.outputDisplay;
    placement.captureDisplay = cfg.captureDisplay;
    auto overlay = std::make_unique<OverlayWindow>(
        placement, d3dDevice.get(), capture.get(), pipeline.get(), ipcServer.get());

    if (!overlay->Create()) {
        Logger::Error("Main", "Overlay window creation failed");
        capture->Stop();
        ipcServer->SendShuttingDown();
        Logger::Shutdown();
        return 1;
    }
    overlayPtr = overlay.get();

    // 7. Everything is up — tell the app
    ipcServer->SendReady();
    Logger::Info("Main", "Step 7: STATUS_READY sent");

    // 8. Run the present loop (blocking — exits on Stop(), capture loss or IPC disconnect)
    Logger::Info("Main", "Step 8: Entering present loop");
    std::cout << "Entering present loop...\n";
    overlay->RunPresentLoop();
    Logger::Info("Main", "Step 8: Present loop exited");

    // -----------------------------------------------------------------------
    // Shutdown (reverse order)
    // -----------------------------------------------------------------------
    Logger::Info("Main", "Shutdown: beginning teardown");
    std::cout << "Shutting down...\n";
    ipcServer->SendShuttingDown();
    Logger::Info("Main", "Shutdown: sent STATUS_SHUTTING_DOWN");

    // Stop the IPC reader first so its handler can't touch what we tear down
    Logger::Info("Main", "Shutdown: stopping IPC server");
    overlayPtr = nullptr;
    pipelinePtr = nullptr;
    ipcServer->Stop();

    Logger::Info("Main", "Shutdown: destroying overlay window");
    overlay.reset();
    Logger::Info("Main", "Shutdown: destroying shader pipeline");
    pipeline.reset();
    Logger::Info("Main", "Shutdown: stopping capture engine");
    capture->Stop();
    capture.reset();
    ipcServer.reset();
    Logger::Info("Main", "Shutdown: releasing D3D11 device");
    d3dDevice.reset();

    Logger::Info("Main", "OverlayHost exited cleanly");
    std::cout << "OverlayHost exited cleanly\n";
    Logger::Shutdown();
    return 0;
}
