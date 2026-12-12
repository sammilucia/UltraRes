#pragma once

#include <cstdint>
#include <string>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>

class IpcServer;

// ---------------------------------------------------------------------------
// D3D11Device — wraps D3D11 device, context, and DXGI swap chain
// ---------------------------------------------------------------------------

class D3D11Device {
public:
    D3D11Device() = default;
    ~D3D11Device() = default;

    D3D11Device(const D3D11Device&) = delete;
    D3D11Device& operator=(const D3D11Device&) = delete;

    // Create the D3D11 device and immediate context.
    // Returns false if device creation fails (sends IPC error code 4).
    bool Init(IpcServer* ipc);

    // Create (or recreate) the swap chain for the given window and dimensions.
    // Uses DXGI flip model (DXGI_SWAP_EFFECT_FLIP_DISCARD).
    // Returns false on failure.
    bool CreateSwapChain(HWND hwnd, uint32_t width, uint32_t height);

    // Resize existing swap chain buffers. Returns false on failure.
    bool ResizeSwapChain(uint32_t width, uint32_t height);

    // Accessors
    ID3D11Device*        GetDevice()  const { return m_device.Get(); }
    ID3D11DeviceContext* GetContext() const { return m_context.Get(); }
    IDXGISwapChain1*     GetSwapChain() const { return m_swapChain.Get(); }

private:
    Microsoft::WRL::ComPtr<ID3D11Device>        m_device;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext>  m_context;
    Microsoft::WRL::ComPtr<IDXGIFactory2>        m_dxgiFactory;
    Microsoft::WRL::ComPtr<IDXGISwapChain1>      m_swapChain;
};
