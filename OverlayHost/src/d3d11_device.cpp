#include "d3d11_device.h"
#include "ipc_server.h"
#include "logger.h"
#include <d3d11_4.h>
#include <iostream>

using Microsoft::WRL::ComPtr;

// ---------------------------------------------------------------------------
// Init — create D3D11 device and cache the DXGI factory for swap chain use
// ---------------------------------------------------------------------------

bool D3D11Device::Init(IpcServer* ipc)
{
    Logger::Info("D3D11", "Creating D3D11 device (hardware, feature level 11_0)");
    D3D_FEATURE_LEVEL featureLevel = D3D_FEATURE_LEVEL_11_0;
    D3D_FEATURE_LEVEL actualLevel  = {};
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;

    HRESULT hr = D3D11CreateDevice(
        nullptr,                    // default adapter
        D3D_DRIVER_TYPE_HARDWARE,
        nullptr,                    // no software rasterizer
        flags,
        &featureLevel, 1,           // request feature level 11_0
        D3D11_SDK_VERSION,
        m_device.ReleaseAndGetAddressOf(),
        &actualLevel,
        m_context.ReleaseAndGetAddressOf()
    );

    if (FAILED(hr)) {
        Logger::HResult("D3D11", "D3D11CreateDevice", hr);
        std::cerr << "D3D11Device: D3D11CreateDevice failed, hr=0x"
                  << std::hex << hr << std::dec << "\n";
        if (ipc) {
            ipc->SendError(IpcErrorCode::D3d11DeviceCreation,
                           "D3D11 device creation failed");
        }
        return false;
    }

    // Capture threads (WGC callbacks, DXGI DD loop) copy frames on the
    // immediate context while the present loop runs the shader pipeline on it.
    ComPtr<ID3D11Multithread> multithread;
    if (SUCCEEDED(m_context.As(&multithread))) {
        multithread->SetMultithreadProtected(TRUE);
    } else {
        Logger::Warn("D3D11", "ID3D11Multithread unavailable — context access is unprotected");
    }

    // Query IDXGIDevice -> IDXGIAdapter -> IDXGIFactory2
    Logger::Info("D3D11", "Querying DXGI interfaces");
    ComPtr<IDXGIDevice> dxgiDevice;
    hr = m_device.As(&dxgiDevice);
    if (FAILED(hr)) {
        std::cerr << "D3D11Device: QueryInterface IDXGIDevice failed\n";
        if (ipc) {
            ipc->SendError(IpcErrorCode::D3d11DeviceCreation,
                           "Failed to query IDXGIDevice");
        }
        return false;
    }

    ComPtr<IDXGIAdapter> adapter;
    hr = dxgiDevice->GetAdapter(adapter.GetAddressOf());
    if (FAILED(hr)) {
        std::cerr << "D3D11Device: GetAdapter failed\n";
        if (ipc) {
            ipc->SendError(IpcErrorCode::D3d11DeviceCreation,
                           "Failed to get DXGI adapter");
        }
        return false;
    }

    hr = adapter->GetParent(IID_PPV_ARGS(m_dxgiFactory.ReleaseAndGetAddressOf()));
    if (FAILED(hr)) {
        Logger::HResult("D3D11", "GetParent IDXGIFactory2", hr);
        std::cerr << "D3D11Device: GetParent IDXGIFactory2 failed\n";
        if (ipc) {
            ipc->SendError(IpcErrorCode::D3d11DeviceCreation,
                           "Failed to get IDXGIFactory2");
        }
        return false;
    }

    Logger::Info("D3D11", "D3D11 device and DXGI factory created successfully");
    return true;
}

// ---------------------------------------------------------------------------
// CreateSwapChain — create a DXGI 1.2 swap chain for the given HWND
// ---------------------------------------------------------------------------

bool D3D11Device::CreateSwapChain(HWND hwnd, uint32_t width, uint32_t height)
{
    Logger::Info("D3D11", "Creating swap chain: hwnd=0x%llX, %ux%u",
                 (unsigned long long)reinterpret_cast<uintptr_t>(hwnd), width, height);
    if (!m_dxgiFactory || !m_device) {
        std::cerr << "D3D11Device: CreateSwapChain called before Init\n";
        return false;
    }

    // Release any existing swap chain
    m_swapChain.Reset();

    DXGI_SWAP_CHAIN_DESC1 desc = {};
    desc.Width       = width;
    desc.Height      = height;
    desc.Format      = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc  = { 1, 0 };
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.BufferCount = 2;
    desc.SwapEffect  = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    desc.Scaling     = DXGI_SCALING_NONE;
    desc.AlphaMode   = DXGI_ALPHA_MODE_IGNORE;

    HRESULT hr = m_dxgiFactory->CreateSwapChainForHwnd(
        m_device.Get(),
        hwnd,
        &desc,
        nullptr,    // no fullscreen desc
        nullptr,    // no restrict-to-output
        m_swapChain.ReleaseAndGetAddressOf()
    );

    if (FAILED(hr)) {
        Logger::HResult("D3D11", "CreateSwapChainForHwnd", hr);
        std::cerr << "D3D11Device: CreateSwapChainForHwnd failed, hr=0x"
                  << std::hex << hr << std::dec << "\n";
        return false;
    }

    // Disable Alt+Enter fullscreen toggle
    m_dxgiFactory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_ALT_ENTER);

    Logger::Info("D3D11", "Swap chain created successfully");
    return true;
}

// ---------------------------------------------------------------------------
// ResizeSwapChain — resize existing swap chain buffers
// ---------------------------------------------------------------------------

bool D3D11Device::ResizeSwapChain(uint32_t width, uint32_t height)
{
    Logger::Info("D3D11", "Resizing swap chain to %ux%u", width, height);
    if (!m_swapChain) {
        std::cerr << "D3D11Device: ResizeSwapChain called with no swap chain\n";
        return false;
    }

    HRESULT hr = m_swapChain->ResizeBuffers(
        0,      // keep existing buffer count
        width,
        height,
        DXGI_FORMAT_UNKNOWN,    // keep existing format
        0
    );

    if (FAILED(hr)) {
        Logger::HResult("D3D11", "ResizeBuffers", hr);
        std::cerr << "D3D11Device: ResizeBuffers failed, hr=0x"
                  << std::hex << hr << std::dec << "\n";
        return false;
    }

    Logger::Info("D3D11", "Swap chain resized successfully");
    return true;
}
