#include "shader_pipeline.h"
#include "ipc_server.h"
#include "logger.h"
#include <d3dcompiler.h>
#include <algorithm>
#include <cmath>
#include <iostream>

using Microsoft::WRL::ComPtr;

// ---------------------------------------------------------------------------
// Constant buffer layout — shared by all shaders
// ---------------------------------------------------------------------------

struct alignas(16) ShaderParams {
    uint32_t srcWidth;
    uint32_t srcHeight;
    uint32_t dstWidth;
    uint32_t dstHeight;
    float    sharpen;       // 0.0–1.0 mapped from 0–100
    float    rcasAttenuation; // FSR RCAS sharpness
    uint32_t integerScale;  // for pixel-perfect mode
    uint32_t _pad0;
};

// ---------------------------------------------------------------------------
// HLSL Compute Shaders (embedded as strings)
// ---------------------------------------------------------------------------

// Shared constant buffer declaration used by all shaders
static const char* k_cbufferDecl = R"(
cbuffer Params : register(b0) {
    uint srcWidth;
    uint srcHeight;
    uint dstWidth;
    uint dstHeight;
    float sharpen;
    float rcasAttenuation;
    uint integerScale;
    uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);
SamplerState        LinearSampler : register(s0);
)";

// --- Lanczos resampling (separable, 3-tap radius) ---

static const char* k_lanczosHorizontalCS = R"(
cbuffer Params : register(b0) {
    uint srcWidth;  uint srcHeight;
    uint dstWidth;  uint dstHeight;
    float sharpen;  float rcasAttenuation;
    uint integerScale; uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);

static const float PI = 3.14159265358979323846;

float sinc(float x) {
    if (abs(x) < 1e-6) return 1.0;
    float px = PI * x;
    return sin(px) / px;
}

float lanczos3(float x) {
    if (abs(x) >= 3.0) return 0.0;
    return sinc(x) * sinc(x / 3.0);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    if (dtid.x >= dstWidth || dtid.y >= srcHeight) return;

    float scale = float(srcWidth) / float(dstWidth);
    float center = (float(dtid.x) + 0.5) * scale - 0.5;
    int start = int(floor(center)) - 2;

    float4 color = float4(0, 0, 0, 0);
    float weightSum = 0.0;

    for (int i = 0; i < 6; i++) {
        int sx = start + i;
        sx = clamp(sx, 0, int(srcWidth) - 1);
        float w = lanczos3(float(sx) - center);
        color += InputTex.Load(int3(sx, dtid.y, 0)) * w;
        weightSum += w;
    }

    if (weightSum > 0.0) color /= weightSum;
    color.a = 1.0;
    OutputTex[dtid.xy] = color;
}
)";

static const char* k_lanczosVerticalCS = R"(
cbuffer Params : register(b0) {
    uint srcWidth;  uint srcHeight;
    uint dstWidth;  uint dstHeight;
    float sharpen;  float rcasAttenuation;
    uint integerScale; uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);

static const float PI = 3.14159265358979323846;

float sinc(float x) {
    if (abs(x) < 1e-6) return 1.0;
    float px = PI * x;
    return sin(px) / px;
}

float lanczos3(float x) {
    if (abs(x) >= 3.0) return 0.0;
    return sinc(x) * sinc(x / 3.0);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    if (dtid.x >= dstWidth || dtid.y >= dstHeight) return;

    float scale = float(srcHeight) / float(dstHeight);
    float center = (float(dtid.y) + 0.5) * scale - 0.5;
    int start = int(floor(center)) - 2;

    float4 color = float4(0, 0, 0, 0);
    float weightSum = 0.0;

    for (int i = 0; i < 6; i++) {
        int sy = start + i;
        sy = clamp(sy, 0, int(srcHeight) - 1);
        float w = lanczos3(float(sy) - center);
        color += InputTex.Load(int3(dtid.x, sy, 0)) * w;
        weightSum += w;
    }

    if (weightSum > 0.0) color /= weightSum;
    color.a = 1.0;
    OutputTex[dtid.xy] = color;
}
)";

// --- FSR 1.0 EASU (Edge-Adaptive Spatial Upsampling) ---

static const char* k_fsrEasuCS = R"(
cbuffer Params : register(b0) {
    uint srcWidth;  uint srcHeight;
    uint dstWidth;  uint dstHeight;
    float sharpen;  float rcasAttenuation;
    uint integerScale; uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);

// Simplified FSR 1.0 EASU — edge-adaptive spatial upsampling.
// Uses a 12-tap filter with edge direction detection for adaptive filtering.

float3 LoadRC(int2 p) {
    p = clamp(p, int2(0, 0), int2(srcWidth - 1, srcHeight - 1));
    return InputTex.Load(int3(p, 0)).rgb;
}

float EdgeWeight(float3 a, float3 b) {
    float3 d = a - b;
    return 1.0 / (1.0 + dot(d, d) * 4.0);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    if (dtid.x >= dstWidth || dtid.y >= dstHeight) return;

    // Map output pixel to input space
    float2 srcPos = (float2(dtid.xy) + 0.5) * float2(srcWidth, srcHeight)
                    / float2(dstWidth, dstHeight) - 0.5;
    int2 srcBase = int2(floor(srcPos));
    float2 frac_ = srcPos - float2(srcBase);

    // Load 4x4 neighborhood (12-tap: skip corners of 4x4)
    float3 b = LoadRC(srcBase + int2(0, -1));
    float3 d = LoadRC(srcBase + int2(-1, 0));
    float3 e = LoadRC(srcBase + int2(0, 0));
    float3 f = LoadRC(srcBase + int2(1, 0));
    float3 h = LoadRC(srcBase + int2(0, 1));
    float3 a = LoadRC(srcBase + int2(-1, -1));
    float3 c = LoadRC(srcBase + int2(1, -1));
    float3 g = LoadRC(srcBase + int2(-1, 1));
    float3 i = LoadRC(srcBase + int2(1, 1));
    float3 j = LoadRC(srcBase + int2(0, 2));
    float3 k = LoadRC(srcBase + int2(2, 0));
    float3 l = LoadRC(srcBase + int2(2, 1));

    // Detect edge direction from the 2x2 core
    float3 hDir = (f + i) - (d + g);  // horizontal gradient
    float3 vDir = (h + g) - (b + c);  // vertical gradient
    float hStr = dot(abs(hDir), float3(1, 1, 1));
    float vStr = dot(abs(vDir), float3(1, 1, 1));

    // Blend weights: bilinear base with edge-adaptive sharpening
    float edgeBlend = saturate(abs(hStr - vStr) / (hStr + vStr + 0.001));

    // Bilinear interpolation of the 2x2 core with edge-aware weighting
    float we = EdgeWeight(e, e);
    float wf = EdgeWeight(e, f);
    float wh = EdgeWeight(e, h);
    float wi = EdgeWeight(e, i);

    // Adjust weights by fractional position
    float w00 = (1.0 - frac_.x) * (1.0 - frac_.y) * we;
    float w10 = frac_.x * (1.0 - frac_.y) * wf;
    float w01 = (1.0 - frac_.x) * frac_.y * wh;
    float w11 = frac_.x * frac_.y * wi;

    // Add contributions from extended neighborhood for edge adaptation
    float wb = (1.0 - frac_.y) * 0.25 * EdgeWeight(e, b);
    float wd = (1.0 - frac_.x) * 0.25 * EdgeWeight(e, d);
    float wff = frac_.x * 0.25 * EdgeWeight(e, f);
    float wj = frac_.y * 0.25 * EdgeWeight(e, j);

    float totalW = w00 + w10 + w01 + w11 + wb + wd + wff + wj;
    float3 result = (e * w00 + f * w10 + h * w01 + i * w11
                     + b * wb + d * wd + f * wff + j * wj) / totalW;

    OutputTex[dtid.xy] = float4(result, 1.0);
}
)";

// --- FSR 1.0 RCAS (Robust Contrast-Adaptive Sharpening) ---

static const char* k_fsrRcasCS = R"(
cbuffer Params : register(b0) {
    uint srcWidth;  uint srcHeight;
    uint dstWidth;  uint dstHeight;
    float sharpen;  float rcasAttenuation;
    uint integerScale; uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);

// FSR 1.0 RCAS — sharpens the EASU output using contrast-adaptive filtering.

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    if (dtid.x >= dstWidth || dtid.y >= dstHeight) return;

    int2 p = int2(dtid.xy);
    float3 e = InputTex.Load(int3(p, 0)).rgb;
    float3 b = InputTex.Load(int3(p + int2(0, -1), 0)).rgb;
    float3 d = InputTex.Load(int3(p + int2(-1, 0), 0)).rgb;
    float3 f = InputTex.Load(int3(p + int2(1, 0), 0)).rgb;
    float3 h = InputTex.Load(int3(p + int2(0, 1), 0)).rgb;

    // Clamp at edges
    if (p.x == 0) d = e;
    if (p.y == 0) b = e;
    if (p.x >= int(dstWidth) - 1) f = e;
    if (p.y >= int(dstHeight) - 1) h = e;

    // Luma (approximate)
    float lB = dot(b, float3(0.299, 0.587, 0.114));
    float lD = dot(d, float3(0.299, 0.587, 0.114));
    float lE = dot(e, float3(0.299, 0.587, 0.114));
    float lF = dot(f, float3(0.299, 0.587, 0.114));
    float lH = dot(h, float3(0.299, 0.587, 0.114));

    // Min/max of cross neighborhood
    float mn = min(min(lB, lD), min(lE, min(lF, lH)));
    float mx = max(max(lB, lD), max(lE, max(lF, lH)));

    // Sharpening weight based on local contrast
    float contrast = mx - mn;
    float w = max(0.0, min(contrast / mx, 1.0));
    w = 1.0 - w;  // less sharpening in high-contrast areas
    w *= rcasAttenuation;  // user-controlled attenuation

    // Apply sharpening: center + w * (center - average_neighbors)
    float3 avg = (b + d + f + h) * 0.25;
    float3 result = e + w * (e - avg);
    result = saturate(result);

    OutputTex[dtid.xy] = float4(result, 1.0);
}
)";

// --- Nearest-neighbor integer scale with black border fill ---

static const char* k_nearestIntegerCS = R"(
cbuffer Params : register(b0) {
    uint srcWidth;  uint srcHeight;
    uint dstWidth;  uint dstHeight;
    float sharpen;  float rcasAttenuation;
    uint integerScale; uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    if (dtid.x >= dstWidth || dtid.y >= dstHeight) return;

    // Compute the scaled image dimensions and centering offsets
    // Signed: when the source is larger than the output (scale 1), the
    // offsets go negative and the source is center-cropped.
    int scaledW = (int)(srcWidth * integerScale);
    int scaledH = (int)(srcHeight * integerScale);
    int offsetX = ((int)dstWidth - scaledW) / 2;
    int offsetY = ((int)dstHeight - scaledH) / 2;
    int x = (int)dtid.x;
    int y = (int)dtid.y;

    // Check if this pixel is within the scaled image area
    if (x >= offsetX && x < offsetX + scaledW &&
        y >= offsetY && y < offsetY + scaledH) {
        // Map back to source pixel (integer division = nearest neighbor)
        uint sx = (uint)(x - offsetX) / integerScale;
        uint sy = (uint)(y - offsetY) / integerScale;
        OutputTex[dtid.xy] = InputTex.Load(int3(sx, sy, 0));
    } else {
        // Black border
        OutputTex[dtid.xy] = float4(0, 0, 0, 1);
    }
}
)";

// --- CAS (Contrast Adaptive Sharpening) ---

static const char* k_casCS = R"(
cbuffer Params : register(b0) {
    uint srcWidth;  uint srcHeight;
    uint dstWidth;  uint dstHeight;
    float sharpen;  float rcasAttenuation;
    uint integerScale; uint _pad0;
};
Texture2D<float4>   InputTex  : register(t0);
RWTexture2D<float4> OutputTex : register(u0);

// AMD CAS — Contrast Adaptive Sharpening.
// sharpen: 0.0 = no sharpening, 1.0 = maximum sharpening.

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    if (dtid.x >= dstWidth || dtid.y >= dstHeight) return;

    int2 p = int2(dtid.xy);

    // Load 3x3 neighborhood
    float3 a = InputTex.Load(int3(p + int2(-1, -1), 0)).rgb;
    float3 b = InputTex.Load(int3(p + int2( 0, -1), 0)).rgb;
    float3 c = InputTex.Load(int3(p + int2( 1, -1), 0)).rgb;
    float3 d = InputTex.Load(int3(p + int2(-1,  0), 0)).rgb;
    float3 e = InputTex.Load(int3(p,                 0)).rgb;
    float3 f = InputTex.Load(int3(p + int2( 1,  0), 0)).rgb;
    float3 g = InputTex.Load(int3(p + int2(-1,  1), 0)).rgb;
    float3 h = InputTex.Load(int3(p + int2( 0,  1), 0)).rgb;
    float3 i = InputTex.Load(int3(p + int2( 1,  1), 0)).rgb;

    // Clamp at image edges
    if (p.x == 0) { a = b; d = e; g = h; }
    if (p.y == 0) { a = d; b = e; c = f; }
    if (p.x >= int(dstWidth) - 1) { c = b; f = e; i = h; }
    if (p.y >= int(dstHeight) - 1) { g = d; h = e; i = f; }

    // Min/max of the cross (b, d, e, f, h)
    float3 mn = min(min(b, d), min(e, min(f, h)));
    float3 mx = max(max(b, d), max(e, max(f, h)));

    // CAS weight: based on local contrast
    // Higher contrast = less sharpening to avoid ringing
    float3 rcpMx = 1.0 / (mx + 0.001);
    float3 amp = saturate(min(mn, 2.0 - mx) * rcpMx);

    // Apply sharpening strength
    amp = sqrt(amp);
    float peak = -1.0 / lerp(8.0, 5.0, sharpen);

    float3 w = amp * peak;

    // Apply filter: weighted sum of cross neighbors vs center
    float3 result = (b * w + d * w + f * w + h * w + e) / (1.0 + 4.0 * w);
    result = saturate(result);

    OutputTex[dtid.xy] = float4(result, 1.0);
}
)";

// ---------------------------------------------------------------------------
// Construction / Destruction
// ---------------------------------------------------------------------------

ShaderPipeline::ShaderPipeline(ID3D11Device* device, ID3D11DeviceContext* context, IpcServer* ipc)
    : m_device(device)
    , m_context(context)
    , m_ipc(ipc)
{
}

ShaderPipeline::~ShaderPipeline() = default;

// ---------------------------------------------------------------------------
// CompileShader — compile HLSL source to a compute shader
// ---------------------------------------------------------------------------

bool ShaderPipeline::CompileShader(const char* hlsl, const char* entryPoint,
                                   ID3D11ComputeShader** outShader)
{
    Logger::Info("Shader", "Compiling shader: entry=%s", entryPoint);
    ComPtr<ID3DBlob> blob;
    ComPtr<ID3DBlob> errors;

    HRESULT hr = D3DCompile(
        hlsl,
        strlen(hlsl),
        nullptr,        // source name (debug)
        nullptr,        // defines
        nullptr,        // includes
        entryPoint,
        "cs_5_0",
        D3DCOMPILE_OPTIMIZATION_LEVEL3,
        0,
        blob.GetAddressOf(),
        errors.GetAddressOf()
    );

    if (FAILED(hr)) {
        std::string errMsg = "Shader compilation failed";
        if (errors) {
            errMsg += ": ";
            errMsg += static_cast<const char*>(errors->GetBufferPointer());
        }
        Logger::Error("Shader", "%s", errMsg.c_str());
        std::cerr << "ShaderPipeline: " << errMsg << "\n";
        if (m_ipc) {
            m_ipc->SendError(IpcErrorCode::ShaderCompilation, errMsg);
        }
        return false;
    }

    hr = m_device->CreateComputeShader(
        blob->GetBufferPointer(),
        blob->GetBufferSize(),
        nullptr,
        outShader
    );

    if (FAILED(hr)) {
        std::string errMsg = "CreateComputeShader failed, hr=0x";
        Logger::HResult("Shader", "CreateComputeShader", hr);
        std::cerr << "ShaderPipeline: " << errMsg << std::hex << hr << std::dec << "\n";
        if (m_ipc) {
            m_ipc->SendError(IpcErrorCode::ShaderCompilation, errMsg);
        }
        return false;
    }

    Logger::Info("Shader", "Shader compiled and created successfully");
    return true;
}

// ---------------------------------------------------------------------------
// Init — compile all compute shaders
// ---------------------------------------------------------------------------

bool ShaderPipeline::Init()
{
    Logger::Info("Shader", "Initializing shader pipeline — compiling all shaders");
    // Compile all shaders — fail fast on any compilation error
    if (!CompileShader(k_lanczosHorizontalCS, "main", m_lanczosDownH.GetAddressOf()))
        return false;
    if (!CompileShader(k_lanczosVerticalCS, "main", m_lanczosDownV.GetAddressOf()))
        return false;

    // Upscale uses the same Lanczos kernel (just different dimensions at dispatch)
    if (!CompileShader(k_lanczosHorizontalCS, "main", m_lanczosUpH.GetAddressOf()))
        return false;
    if (!CompileShader(k_lanczosVerticalCS, "main", m_lanczosUpV.GetAddressOf()))
        return false;

    if (!CompileShader(k_fsrEasuCS, "main", m_fsrEasu.GetAddressOf()))
        return false;
    if (!CompileShader(k_fsrRcasCS, "main", m_fsrRcas.GetAddressOf()))
        return false;
    if (!CompileShader(k_nearestIntegerCS, "main", m_nearestInteger.GetAddressOf()))
        return false;
    if (!CompileShader(k_casCS, "main", m_cas.GetAddressOf()))
        return false;

    // Create constant buffer
    D3D11_BUFFER_DESC cbDesc = {};
    cbDesc.ByteWidth      = sizeof(ShaderParams);
    cbDesc.Usage           = D3D11_USAGE_DYNAMIC;
    cbDesc.BindFlags       = D3D11_BIND_CONSTANT_BUFFER;
    cbDesc.CPUAccessFlags  = D3D11_CPU_ACCESS_WRITE;

    HRESULT hr = m_device->CreateBuffer(&cbDesc, nullptr, m_paramsCB.GetAddressOf());
    if (FAILED(hr)) {
        Logger::HResult("Shader", "CreateBuffer (constant buffer)", hr);
        std::cerr << "ShaderPipeline: CreateBuffer (CB) failed, hr=0x"
                  << std::hex << hr << std::dec << "\n";
        if (m_ipc) {
            m_ipc->SendError(IpcErrorCode::ShaderCompilation,
                             "Failed to create shader constant buffer");
        }
        return false;
    }

    Logger::Info("Shader", "All shaders compiled, constant buffer created — pipeline ready");
    return true;
}

// ---------------------------------------------------------------------------
// Texture helpers
// ---------------------------------------------------------------------------

ComPtr<ID3D11Texture2D> ShaderPipeline::CreateIntermediateTexture(uint32_t w, uint32_t h)
{
    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width            = w;
    desc.Height           = h;
    desc.MipLevels        = 1;
    desc.ArraySize        = 1;
    desc.Format           = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc       = { 1, 0 };
    desc.Usage            = D3D11_USAGE_DEFAULT;
    desc.BindFlags        = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;

    ComPtr<ID3D11Texture2D> tex;
    HRESULT hr = m_device->CreateTexture2D(&desc, nullptr, tex.GetAddressOf());
    if (FAILED(hr)) {
        std::cerr << "ShaderPipeline: CreateTexture2D failed (" << w << "x" << h
                  << "), hr=0x" << std::hex << hr << std::dec << "\n";
        return nullptr;
    }
    return tex;
}

ComPtr<ID3D11ShaderResourceView> ShaderPipeline::CreateSRV(ID3D11Texture2D* tex)
{
    D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = {};
    srvDesc.Format                    = DXGI_FORMAT_B8G8R8A8_UNORM;
    srvDesc.ViewDimension             = D3D11_SRV_DIMENSION_TEXTURE2D;
    srvDesc.Texture2D.MipLevels       = 1;
    srvDesc.Texture2D.MostDetailedMip = 0;

    ComPtr<ID3D11ShaderResourceView> srv;
    m_device->CreateShaderResourceView(tex, &srvDesc, srv.GetAddressOf());
    return srv;
}

ComPtr<ID3D11UnorderedAccessView> ShaderPipeline::CreateUAV(ID3D11Texture2D* tex)
{
    D3D11_UNORDERED_ACCESS_VIEW_DESC uavDesc = {};
    uavDesc.Format             = DXGI_FORMAT_B8G8R8A8_UNORM;
    uavDesc.ViewDimension      = D3D11_UAV_DIMENSION_TEXTURE2D;
    uavDesc.Texture2D.MipSlice = 0;

    ComPtr<ID3D11UnorderedAccessView> uav;
    m_device->CreateUnorderedAccessView(tex, &uavDesc, uav.GetAddressOf());
    return uav;
}

// ---------------------------------------------------------------------------
// EnsureIntermediateTextures — create/recreate when dimensions change
// ---------------------------------------------------------------------------

void ShaderPipeline::EnsureIntermediateTextures()
{
    // Determine needed intermediate dimensions based on mode
    uint32_t needW0 = 0, needH0 = 0;
    uint32_t needW1 = 0, needH1 = 0;

    switch (m_mode) {
    case ScalingMode::Downscale:
    case ScalingMode::LanczosUp:
        // Horizontal pass outputs (dstWidth x srcHeight), vertical pass outputs to m_output
        needW0 = m_dstWidth;  needH0 = m_srcHeight;
        break;
    case ScalingMode::Fsr1:
        // EASU outputs at dst dims, RCAS writes to m_output
        needW0 = m_dstWidth;  needH0 = m_dstHeight;
        break;
    case ScalingMode::PixelPerfect:
        // Single pass, no intermediates needed
        break;
    }

    // intermediate1 is the CAS sharpen target (always dst dims). Allocated
    // regardless of the current sharpen value since it can change over IPC.
    if (m_mode != ScalingMode::PixelPerfect) {
        needW1 = m_dstWidth;  needH1 = m_dstHeight;
    }

    // Recreate intermediate0 if needed
    if (needW0 > 0 && needH0 > 0 && (m_interW0 != needW0 || m_interH0 != needH0)) {
        m_intermediate0 = CreateIntermediateTexture(needW0, needH0);
        m_interW0 = needW0;
        m_interH0 = needH0;
    }

    // Recreate intermediate1 if needed
    if (needW1 > 0 && needH1 > 0 && (m_interW1 != needW1 || m_interH1 != needH1)) {
        m_intermediate1 = CreateIntermediateTexture(needW1, needH1);
        m_interW1 = needW1;
        m_interH1 = needH1;
    } else if (needW1 == 0) {
        m_intermediate1.Reset();
        m_interW1 = 0;
        m_interH1 = 0;
    }

    // Recreate output texture if needed
    if (m_outW != m_dstWidth || m_outH != m_dstHeight) {
        m_output = CreateIntermediateTexture(m_dstWidth, m_dstHeight);
        m_outW = m_dstWidth;
        m_outH = m_dstHeight;
    }
}

// ---------------------------------------------------------------------------
// Configure — set pipeline mode and parameters
// ---------------------------------------------------------------------------

void ShaderPipeline::Configure(ScalingMode mode, ScalingFactor /*factor*/, int sharpenPercent,
                               uint32_t srcWidth, uint32_t srcHeight,
                               uint32_t dstWidth, uint32_t dstHeight)
{
    Logger::Info("Shader", "Configure: mode=%d, sharpen=%d, src=%ux%u, dst=%ux%u",
                 static_cast<int>(mode), sharpenPercent, srcWidth, srcHeight, dstWidth, dstHeight);
    m_configuredMode = mode;
    m_mode           = mode;
    m_sharpenPercent = std::clamp(sharpenPercent, 0, 100);
    m_srcWidth       = srcWidth;
    m_srcHeight      = srcHeight;
    m_dstWidth       = dstWidth;
    m_dstHeight      = dstHeight;

    EnsureIntermediateTextures();
}

// ---------------------------------------------------------------------------
// SetSharpenPercent — update sharpen without full reconfigure
// ---------------------------------------------------------------------------

void ShaderPipeline::SetSharpenPercent(int percent)
{
    m_sharpenPercent = std::clamp(percent, 0, 100);
}

// ---------------------------------------------------------------------------
// Dispatch — run a compute shader on the given SRV → UAV
// ---------------------------------------------------------------------------

void ShaderPipeline::Dispatch(ID3D11ComputeShader* shader, ID3D11Buffer* cbuf,
                              ID3D11ShaderResourceView* srv, ID3D11UnorderedAccessView* uav,
                              uint32_t width, uint32_t height)
{
    m_context->CSSetShader(shader, nullptr, 0);
    m_context->CSSetConstantBuffers(0, 1, &cbuf);
    m_context->CSSetShaderResources(0, 1, &srv);
    m_context->CSSetUnorderedAccessViews(0, 1, &uav, nullptr);

    // Dispatch with 8x8 thread groups
    uint32_t groupsX = (width  + 7) / 8;
    uint32_t groupsY = (height + 7) / 8;
    m_context->Dispatch(groupsX, groupsY, 1);

    // Unbind resources to avoid hazards
    ID3D11ShaderResourceView*  nullSRV = nullptr;
    ID3D11UnorderedAccessView* nullUAV = nullptr;
    m_context->CSSetShaderResources(0, 1, &nullSRV);
    m_context->CSSetUnorderedAccessViews(0, 1, &nullUAV, nullptr);
}

// ---------------------------------------------------------------------------
// UpdateCB — map and write constant buffer with current parameters
// ---------------------------------------------------------------------------

static void UpdateCB(ID3D11DeviceContext* ctx, ID3D11Buffer* cb, const ShaderParams& params)
{
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    HRESULT hr = ctx->Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped);
    if (SUCCEEDED(hr)) {
        memcpy(mapped.pData, &params, sizeof(params));
        ctx->Unmap(cb, 0);
    }
}

// ---------------------------------------------------------------------------
// ApplyCas — sharpen m_output in place (via intermediate1)
// ---------------------------------------------------------------------------

void ShaderPipeline::ApplyCas(float sharpenNorm)
{
    if (m_sharpenPercent <= 0 || !m_intermediate1)
        return;

    ShaderParams p = {};
    p.srcWidth  = m_dstWidth;
    p.srcHeight = m_dstHeight;
    p.dstWidth  = m_dstWidth;
    p.dstHeight = m_dstHeight;
    p.sharpen   = sharpenNorm;
    UpdateCB(m_context, m_paramsCB.Get(), p);

    auto srv = CreateSRV(m_output.Get());
    auto uav = CreateUAV(m_intermediate1.Get());
    Dispatch(m_cas.Get(), m_paramsCB.Get(), srv.Get(), uav.Get(), m_dstWidth, m_dstHeight);

    m_context->CopyResource(m_output.Get(), m_intermediate1.Get());
}

// ---------------------------------------------------------------------------
// SetDimensions — called every frame; reallocates only when sizes change
// ---------------------------------------------------------------------------

void ShaderPipeline::SetDimensions(uint32_t srcWidth, uint32_t srcHeight,
                                   uint32_t dstWidth, uint32_t dstHeight)
{
    if (srcWidth == m_srcWidth && srcHeight == m_srcHeight &&
        dstWidth == m_dstWidth && dstHeight == m_dstHeight)
        return;

    m_srcWidth  = srcWidth;
    m_srcHeight = srcHeight;
    m_dstWidth  = dstWidth;
    m_dstHeight = dstHeight;

    bool shrinking = static_cast<uint64_t>(srcWidth) * srcHeight > static_cast<uint64_t>(dstWidth) * dstHeight;
    if (m_configuredMode == ScalingMode::PixelPerfect)
        m_mode = ScalingMode::PixelPerfect;
    else if (shrinking)
        m_mode = ScalingMode::Downscale;
    else if (m_configuredMode == ScalingMode::Downscale)
        m_mode = ScalingMode::LanczosUp;
    else
        m_mode = m_configuredMode;

    Logger::Info("Shader", "Dimensions: src=%ux%u, dst=%ux%u, mode=%d",
                 srcWidth, srcHeight, dstWidth, dstHeight, static_cast<int>(m_mode));
    EnsureIntermediateTextures();
}

// ---------------------------------------------------------------------------
// Process — run the configured pipeline stages on the input texture
// ---------------------------------------------------------------------------

ID3D11Texture2D* ShaderPipeline::Process(ID3D11Texture2D* input)
{
    if (!input || !m_output)
        return nullptr;

    float sharpenNorm = static_cast<float>(m_sharpenPercent) / 100.0f;

    switch (m_mode) {

    // -----------------------------------------------------------------
    // Downscale: Lanczos H → Lanczos V → CAS (optional)
    // -----------------------------------------------------------------
    case ScalingMode::Downscale: {
        auto inputSRV = CreateSRV(input);

        // Stage 1a: Lanczos horizontal (srcW x srcH) → (dstW x srcH)
        {
            ShaderParams p = {};
            p.srcWidth  = m_srcWidth;
            p.srcHeight = m_srcHeight;
            p.dstWidth  = m_dstWidth;
            p.dstHeight = m_srcHeight;  // height unchanged in horizontal pass
            UpdateCB(m_context, m_paramsCB.Get(), p);

            auto uav = CreateUAV(m_intermediate0.Get());
            Dispatch(m_lanczosDownH.Get(), m_paramsCB.Get(),
                     inputSRV.Get(), uav.Get(), m_dstWidth, m_srcHeight);
        }

        // Stage 1b: Lanczos vertical (dstW x srcH) → (dstW x dstH)
        {
            ShaderParams p = {};
            p.srcWidth  = m_dstWidth;
            p.srcHeight = m_srcHeight;
            p.dstWidth  = m_dstWidth;
            p.dstHeight = m_dstHeight;
            UpdateCB(m_context, m_paramsCB.Get(), p);

            auto srv = CreateSRV(m_intermediate0.Get());
            auto uav = CreateUAV(m_output.Get());
            Dispatch(m_lanczosDownV.Get(), m_paramsCB.Get(),
                     srv.Get(), uav.Get(), m_dstWidth, m_dstHeight);
        }

        // Stage 2: CAS sharpen (if > 0%)
        ApplyCas(sharpenNorm);

        return m_output.Get();
    }

    // -----------------------------------------------------------------
    // FSR 1.0: EASU → RCAS → CAS (optional)
    // -----------------------------------------------------------------
    case ScalingMode::Fsr1: {
        auto inputSRV = CreateSRV(input);

        // Stage 1: FSR EASU (src → dst dimensions)
        {
            ShaderParams p = {};
            p.srcWidth  = m_srcWidth;
            p.srcHeight = m_srcHeight;
            p.dstWidth  = m_dstWidth;
            p.dstHeight = m_dstHeight;
            UpdateCB(m_context, m_paramsCB.Get(), p);

            auto uav = CreateUAV(m_intermediate0.Get());
            Dispatch(m_fsrEasu.Get(), m_paramsCB.Get(),
                     inputSRV.Get(), uav.Get(), m_dstWidth, m_dstHeight);
        }

        // Stage 2: FSR RCAS (sharpen the EASU output)
        {
            ShaderParams p = {};
            p.srcWidth       = m_dstWidth;
            p.srcHeight      = m_dstHeight;
            p.dstWidth       = m_dstWidth;
            p.dstHeight      = m_dstHeight;
            p.rcasAttenuation = sharpenNorm;
            UpdateCB(m_context, m_paramsCB.Get(), p);

            auto srv = CreateSRV(m_intermediate0.Get());
            auto uav = CreateUAV(m_output.Get());
            Dispatch(m_fsrRcas.Get(), m_paramsCB.Get(),
                     srv.Get(), uav.Get(), m_dstWidth, m_dstHeight);
        }

        // Stage 3: CAS (if > 0%)
        ApplyCas(sharpenNorm);

        return m_output.Get();
    }

    // -----------------------------------------------------------------
    // Lanczos Upscale: Lanczos H → Lanczos V → CAS (optional)
    // -----------------------------------------------------------------
    case ScalingMode::LanczosUp: {
        auto inputSRV = CreateSRV(input);

        // Stage 1a: Lanczos horizontal (srcW x srcH) → (dstW x srcH)
        {
            ShaderParams p = {};
            p.srcWidth  = m_srcWidth;
            p.srcHeight = m_srcHeight;
            p.dstWidth  = m_dstWidth;
            p.dstHeight = m_srcHeight;
            UpdateCB(m_context, m_paramsCB.Get(), p);

            auto uav = CreateUAV(m_intermediate0.Get());
            Dispatch(m_lanczosUpH.Get(), m_paramsCB.Get(),
                     inputSRV.Get(), uav.Get(), m_dstWidth, m_srcHeight);
        }

        // Stage 1b: Lanczos vertical (dstW x srcH) → (dstW x dstH)
        {
            ShaderParams p = {};
            p.srcWidth  = m_dstWidth;
            p.srcHeight = m_srcHeight;
            p.dstWidth  = m_dstWidth;
            p.dstHeight = m_dstHeight;
            UpdateCB(m_context, m_paramsCB.Get(), p);

            auto srv = CreateSRV(m_intermediate0.Get());
            auto uav = CreateUAV(m_output.Get());
            Dispatch(m_lanczosUpV.Get(), m_paramsCB.Get(),
                     srv.Get(), uav.Get(), m_dstWidth, m_dstHeight);
        }

        // Stage 2: CAS sharpen (if > 0%)
        ApplyCas(sharpenNorm);

        return m_output.Get();
    }

    // -----------------------------------------------------------------
    // Pixel-Perfect: Nearest-neighbor integer scale + black borders
    // -----------------------------------------------------------------
    case ScalingMode::PixelPerfect: {
        auto inputSRV = CreateSRV(input);

        // Compute largest integer scale factor
        uint32_t scaleX = (m_srcWidth > 0)  ? m_dstWidth  / m_srcWidth  : 1;
        uint32_t scaleY = (m_srcHeight > 0) ? m_dstHeight / m_srcHeight : 1;
        uint32_t scale  = (std::max)(1u, (std::min)(scaleX, scaleY));

        ShaderParams p = {};
        p.srcWidth     = m_srcWidth;
        p.srcHeight    = m_srcHeight;
        p.dstWidth     = m_dstWidth;
        p.dstHeight    = m_dstHeight;
        p.integerScale = scale;
        UpdateCB(m_context, m_paramsCB.Get(), p);

        auto uav = CreateUAV(m_output.Get());
        Dispatch(m_nearestInteger.Get(), m_paramsCB.Get(),
                 inputSRV.Get(), uav.Get(), m_dstWidth, m_dstHeight);

        return m_output.Get();
    }

    } // switch

    return nullptr;
}
