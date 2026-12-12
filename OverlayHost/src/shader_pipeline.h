#pragma once

#include <cstdint>
#include <d3d11.h>
#include <wrl/client.h>

class IpcServer;

// ---------------------------------------------------------------------------
// Scaling enums (must match main.cpp definitions)
// ---------------------------------------------------------------------------

enum class ScalingMode { Downscale, Fsr1, LanczosUp, PixelPerfect };
enum class ScalingFactor { None, Area178x, Area225x, Area400x };

// ---------------------------------------------------------------------------
// ShaderPipeline — D3D11 compute shader pipeline for frame scaling
// ---------------------------------------------------------------------------

class ShaderPipeline {
public:
    ShaderPipeline(ID3D11Device* device, ID3D11DeviceContext* context, IpcServer* ipc);
    ~ShaderPipeline();

    ShaderPipeline(const ShaderPipeline&) = delete;
    ShaderPipeline& operator=(const ShaderPipeline&) = delete;

    // Compile all shaders. Returns false on failure (sends IPC error code 5).
    bool Init();

    // Configure the pipeline for a specific mode and parameters.
    void Configure(ScalingMode mode, ScalingFactor factor, int sharpenPercent,
                   uint32_t srcWidth, uint32_t srcHeight,
                   uint32_t dstWidth, uint32_t dstHeight);

    // Process a frame: run the configured shader stages on the input texture,
    // write result to the output texture.
    // Returns the output texture (owned by the pipeline, caller must NOT release).
    ID3D11Texture2D* Process(ID3D11Texture2D* input);

    // Update sharpen intensity without reconfiguring the whole pipeline.
    void SetSharpenPercent(int percent);

    // Update source/destination sizes (cheap when unchanged — call per frame).
    void SetDimensions(uint32_t srcWidth, uint32_t srcHeight,
                       uint32_t dstWidth, uint32_t dstHeight);

    // The configured mode (m_mode is the one in effect for the current sizes)
    ScalingMode GetMode() const { return m_configuredMode; }

private:
    // Shader compilation helper
    bool CompileShader(const char* hlsl, const char* entryPoint,
                       ID3D11ComputeShader** outShader);

    // Create or recreate intermediate textures when dimensions change
    void EnsureIntermediateTextures();

    // CAS sharpen pass over m_output (no-op at 0%)
    void ApplyCas(float sharpenNorm);

    // Dispatch a compute shader with the given dimensions
    void Dispatch(ID3D11ComputeShader* shader, ID3D11Buffer* cbuf,
                  ID3D11ShaderResourceView* srv, ID3D11UnorderedAccessView* uav,
                  uint32_t width, uint32_t height);

    // Create SRV/UAV for a texture
    Microsoft::WRL::ComPtr<ID3D11ShaderResourceView>  CreateSRV(ID3D11Texture2D* tex);
    Microsoft::WRL::ComPtr<ID3D11UnorderedAccessView>  CreateUAV(ID3D11Texture2D* tex);

    // Create a texture with SRV+UAV bind flags
    Microsoft::WRL::ComPtr<ID3D11Texture2D> CreateIntermediateTexture(uint32_t w, uint32_t h);

    // Device references (not owned)
    ID3D11Device*        m_device  = nullptr;
    ID3D11DeviceContext* m_context = nullptr;
    IpcServer*           m_ipc     = nullptr;

    // Compiled compute shaders
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_lanczosDownH;   // Lanczos horizontal pass
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_lanczosDownV;   // Lanczos vertical pass
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_lanczosUpH;     // Lanczos upscale horizontal
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_lanczosUpV;     // Lanczos upscale vertical
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_fsrEasu;        // FSR 1.0 EASU
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_fsrRcas;        // FSR 1.0 RCAS
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_nearestInteger; // Nearest-neighbor integer scale
    Microsoft::WRL::ComPtr<ID3D11ComputeShader> m_cas;            // CAS sharpening

    // Constant buffer for shader parameters
    Microsoft::WRL::ComPtr<ID3D11Buffer> m_paramsCB;

    // Pipeline configuration. The game can change its resolution mid-session,
    // so the effective mode follows the scaling direction: an upscale mode is
    // swapped for Downscale when the source is larger, and vice versa.
    ScalingMode   m_configuredMode = ScalingMode::Downscale;
    ScalingMode   m_mode          = ScalingMode::Downscale;
    int           m_sharpenPercent = 50;
    uint32_t      m_srcWidth      = 0;
    uint32_t      m_srcHeight     = 0;
    uint32_t      m_dstWidth      = 0;
    uint32_t      m_dstHeight     = 0;

    // Intermediate textures (recreated when dimensions change)
    Microsoft::WRL::ComPtr<ID3D11Texture2D> m_intermediate0; // between passes
    Microsoft::WRL::ComPtr<ID3D11Texture2D> m_intermediate1; // CAS sharpen target (dst dims)
    Microsoft::WRL::ComPtr<ID3D11Texture2D> m_output;        // final output

    uint32_t m_interW0 = 0, m_interH0 = 0;
    uint32_t m_interW1 = 0, m_interH1 = 0;
    uint32_t m_outW    = 0, m_outH    = 0;
};
