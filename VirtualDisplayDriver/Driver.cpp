/*
 * UltraRes Virtual Display Driver — based on MttVDD (Virtual-Display-Driver) architecture.
 * IddCx UMDF indirect display driver with registry-based monitor management.
 *
 * Matches MttVDD callback patterns exactly:
 *   - Same IndirectDeviceContextWrapper context type
 *   - Same hardcoded 256-byte EDID (s_BaseEdid / hardcodedEdid)
 *   - Same IDD_IS_FIELD_AVAILABLE v2 callback branch
 *   - Same IDD_IS_FUNCTION_AVAILABLE buffer acquisition path
 *   - Same D3D device caching by LUID
 *
 * Stripped from MttVDD: XML settings, named pipe, HDR metadata, color space,
 *   EDID customization, logging to file, adapter selection, hardware cursor.
 *
 * Copyright (c) SammiLucia — MIT License
 */

#include "Driver.h"

#include <vector>
#include <algorithm>
#include <sstream>
#include <string>
#include <map>
#include <mutex>

using namespace std;
using namespace Microsoft::IndirectDisp;
using namespace Microsoft::WRL;

// ============================================================================
// Forward declarations — matching MttVDD naming convention
// ============================================================================
extern "C" DRIVER_INITIALIZE DriverEntry;

EVT_WDF_DRIVER_DEVICE_ADD                          VirtualDisplayDriverDeviceAdd;
EVT_WDF_DEVICE_D0_ENTRY                            VirtualDisplayDriverDeviceD0Entry;

EVT_IDD_CX_ADAPTER_INIT_FINISHED                   VirtualDisplayDriverAdapterInitFinished;
EVT_IDD_CX_ADAPTER_COMMIT_MODES                    VirtualDisplayDriverAdapterCommitModes;

EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION               VirtualDisplayDriverParseMonitorDescription;
EVT_IDD_CX_MONITOR_GET_DEFAULT_DESCRIPTION_MODES   VirtualDisplayDriverMonitorGetDefaultModes;
EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES              VirtualDisplayDriverMonitorQueryModes;

EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN                VirtualDisplayDriverMonitorAssignSwapChain;
EVT_IDD_CX_MONITOR_UNASSIGN_SWAPCHAIN              VirtualDisplayDriverMonitorUnassignSwapChain;

// v2 callbacks (IddCx 1.10+)
EVT_IDD_CX_ADAPTER_QUERY_TARGET_INFO               VirtualDisplayDriverEvtIddCxAdapterQueryTargetInfo;
EVT_IDD_CX_MONITOR_SET_DEFAULT_HDR_METADATA        VirtualDisplayDriverEvtIddCxMonitorSetDefaultHdrMetadata;
EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION2              VirtualDisplayDriverEvtIddCxParseMonitorDescription2;
EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES2             VirtualDisplayDriverEvtIddCxMonitorQueryTargetModes2;
EVT_IDD_CX_ADAPTER_COMMIT_MODES2                   VirtualDisplayDriverEvtIddCxAdapterCommitModes2;
EVT_IDD_CX_MONITOR_SET_GAMMA_RAMP                  VirtualDisplayDriverEvtIddCxMonitorSetGammaRamp;

// ============================================================================
// Monitor modes — populated per-monitor from registry
// Each entry: (width, height, vsync_numerator, vsync_denominator)
// ============================================================================
static vector<tuple<int, int, int, int>> g_MonitorModes;
static vector<DISPLAYCONFIG_VIDEO_SIGNAL_INFO> g_KnownMonitorModes2;

// ============================================================================
// D3D device cache statics
// ============================================================================
std::map<LUID, std::shared_ptr<Direct3DDevice>, LuidComparator> IndirectDeviceContext::s_DeviceCache;
std::mutex IndirectDeviceContext::s_DeviceCacheMutex;

// ============================================================================
// WDF context wrapper — same struct used on device, adapter, AND monitor objects
// (matching MttVDD pattern exactly — IddCx requires this)
// ============================================================================
struct IndirectDeviceContextWrapper
{
    IndirectDeviceContext* pContext;

    void Cleanup()
    {
        delete pContext;
        pContext = nullptr;
    }
};

// This macro creates the methods for accessing an IndirectDeviceContextWrapper as a context for a WDF object
WDF_DECLARE_CONTEXT_TYPE(IndirectDeviceContextWrapper);

// ============================================================================
// Hardcoded 256-byte EDID — identical to MttVDD's hardcodedEdid
// Base block (128 bytes) + CEA extension (128 bytes)
// ============================================================================
static const BYTE s_BaseEdid[256] = {
    0x00,0xff,0xff,0xff,0xff,0xff,0xff,0x00,0x36,0x94,0x37,0x13,0xe7,0x1e,0xe7,0x1e,
    0x1c,0x22,0x01,0x03,0x80,0x32,0x1f,0x78,0x07,0xee,0x95,0xa3,0x54,0x4c,0x99,0x26,
    0x0f,0x50,0x54,0x00,0x00,0x00,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,
    0x01,0x01,0x01,0x01,0x01,0x01,0x02,0x3a,0x80,0x18,0x71,0x38,0x2d,0x40,0x58,0x2c,
    0x45,0x00,0x63,0xc8,0x10,0x00,0x00,0x06,0x00,0x00,0x00,0xfd,0x00,0x17,0xf0,0x0f,
    0xff,0x37,0x00,0x0a,0x20,0x20,0x20,0x20,0x20,0x20,0x00,0x00,0x00,0x10,0x00,0x00,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0xfc,
    0x00,0x56,0x44,0x44,0x20,0x62,0x79,0x20,0x4d,0x54,0x54,0x0a,0x20,0x20,0x01,0xc2,
    0x02,0x03,0x20,0x40,0xe6,0x06,0x0d,0x01,0xa2,0xa2,0x10,0xe3,0x05,0xd8,0x00,0x67,
    0xd8,0x5d,0xc4,0x01,0x6e,0x80,0x00,0x68,0x03,0x0c,0x00,0x00,0x00,0x30,0x00,0x0b,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x8c
};

// ============================================================================
// DllMain / DriverEntry / EvtDriverUnload — matching MttVDD
// ============================================================================
extern "C" BOOL WINAPI DllMain(
    _In_ HINSTANCE hInstance,
    _In_ UINT dwReason,
    _In_opt_ LPVOID lpReserved)
{
    UNREFERENCED_PARAMETER(hInstance);
    UNREFERENCED_PARAMETER(lpReserved);
    UNREFERENCED_PARAMETER(dwReason);
    return TRUE;
}

static void EvtDriverUnload(WDFDRIVER Driver)
{
    UNREFERENCED_PARAMETER(Driver);
}

_Use_decl_annotations_
extern "C" NTSTATUS DriverEntry(
    PDRIVER_OBJECT  pDriverObject,
    PUNICODE_STRING pRegistryPath
)
{
    WDF_DRIVER_CONFIG Config;
    NTSTATUS Status;

    WDF_OBJECT_ATTRIBUTES Attributes;
    WDF_OBJECT_ATTRIBUTES_INIT(&Attributes);

    WDF_DRIVER_CONFIG_INIT(&Config, VirtualDisplayDriverDeviceAdd);
    Config.EvtDriverUnload = EvtDriverUnload;

    Status = WdfDriverCreate(pDriverObject, pRegistryPath, &Attributes, &Config, WDF_NO_HANDLE);
    return Status;
}

// ============================================================================
// VirtualDisplayDriverDeviceAdd — matching MttVDD exactly
// ============================================================================
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverDeviceAdd(WDFDRIVER Driver, PWDFDEVICE_INIT pDeviceInit)
{
    NTSTATUS Status = STATUS_SUCCESS;
    WDF_PNPPOWER_EVENT_CALLBACKS PnpPowerCallbacks;

    UNREFERENCED_PARAMETER(Driver);

    // Register for power callbacks — only D0Entry needed
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&PnpPowerCallbacks);
    PnpPowerCallbacks.EvtDeviceD0Entry = VirtualDisplayDriverDeviceD0Entry;
    WdfDeviceInitSetPnpPowerEventCallbacks(pDeviceInit, &PnpPowerCallbacks);

    IDD_CX_CLIENT_CONFIG IddConfig;
    IDD_CX_CLIENT_CONFIG_INIT(&IddConfig);

    // Always-registered callbacks
    IddConfig.EvtIddCxAdapterInitFinished = VirtualDisplayDriverAdapterInitFinished;
    IddConfig.EvtIddCxMonitorGetDefaultDescriptionModes = VirtualDisplayDriverMonitorGetDefaultModes;
    IddConfig.EvtIddCxMonitorAssignSwapChain = VirtualDisplayDriverMonitorAssignSwapChain;
    IddConfig.EvtIddCxMonitorUnassignSwapChain = VirtualDisplayDriverMonitorUnassignSwapChain;

    // v2 callback branch — matching MttVDD's IDD_IS_FIELD_AVAILABLE check exactly
    if (IDD_IS_FIELD_AVAILABLE(IDD_CX_CLIENT_CONFIG, EvtIddCxAdapterQueryTargetInfo))
    {
        IddConfig.EvtIddCxAdapterQueryTargetInfo = VirtualDisplayDriverEvtIddCxAdapterQueryTargetInfo;
        IddConfig.EvtIddCxMonitorSetDefaultHdrMetaData = VirtualDisplayDriverEvtIddCxMonitorSetDefaultHdrMetadata;
        IddConfig.EvtIddCxParseMonitorDescription2 = VirtualDisplayDriverEvtIddCxParseMonitorDescription2;
        IddConfig.EvtIddCxMonitorQueryTargetModes2 = VirtualDisplayDriverEvtIddCxMonitorQueryTargetModes2;
        IddConfig.EvtIddCxAdapterCommitModes2 = VirtualDisplayDriverEvtIddCxAdapterCommitModes2;
        IddConfig.EvtIddCxMonitorSetGammaRamp = VirtualDisplayDriverEvtIddCxMonitorSetGammaRamp;
    }
    else
    {
        IddConfig.EvtIddCxParseMonitorDescription = VirtualDisplayDriverParseMonitorDescription;
        IddConfig.EvtIddCxMonitorQueryTargetModes = VirtualDisplayDriverMonitorQueryModes;
        IddConfig.EvtIddCxAdapterCommitModes = VirtualDisplayDriverAdapterCommitModes;
    }

    Status = IddCxDeviceInitConfig(pDeviceInit, &IddConfig);
    if (!NT_SUCCESS(Status))
        return Status;

    WDF_OBJECT_ATTRIBUTES Attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&Attr, IndirectDeviceContextWrapper);
    Attr.EvtCleanupCallback = [](WDFOBJECT Object)
    {
        auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(Object);
        if (pContext)
        {
            pContext->Cleanup();
        }
    };

    WDFDEVICE Device = nullptr;
    Status = WdfDeviceCreate(&pDeviceInit, &Attr, &Device);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = IddCxDeviceInitialize(Device);
    if (!NT_SUCCESS(Status))
        return Status;

    // Create a new device context object and attach it to the WDF device object
    auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(Device);
    if (pContext)
    {
        pContext->pContext = new IndirectDeviceContext(Device);
    }
    else
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    return Status;
}

// ============================================================================
// VirtualDisplayDriverDeviceD0Entry — matching MttVDD
// ============================================================================
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverDeviceD0Entry(WDFDEVICE Device, WDF_POWER_DEVICE_STATE PreviousState)
{
    UNREFERENCED_PARAMETER(PreviousState);

    auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(Device);
    if (pContext && pContext->pContext)
    {
        pContext->pContext->InitAdapter();
    }
    else
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    return STATUS_SUCCESS;
}

// ============================================================================
// Direct3DDevice — matching MttVDD
// ============================================================================
#pragma region Direct3DDevice

Direct3DDevice::Direct3DDevice(LUID AdapterLuid) : AdapterLuid(AdapterLuid)
{
}

Direct3DDevice::Direct3DDevice() : AdapterLuid({})
{
}

HRESULT Direct3DDevice::Init()
{
    HRESULT hr;

    hr = CreateDXGIFactory2(0, IID_PPV_ARGS(&DxgiFactory));
    if (FAILED(hr))
        return hr;

    // Find the specified render adapter
    hr = DxgiFactory->EnumAdapterByLuid(AdapterLuid, IID_PPV_ARGS(&Adapter));
    if (FAILED(hr))
        return hr;

    // Create a D3D device using the render adapter. BGRA support is required by the WHQL test suite.
    // Feature levels matching MttVDD
    D3D_FEATURE_LEVEL featureLevels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    D3D_FEATURE_LEVEL featureLevel;

    hr = D3D11CreateDevice(Adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT, featureLevels, ARRAYSIZE(featureLevels),
        D3D11_SDK_VERSION, &Device, &featureLevel, &DeviceContext);

    return hr;
}

#pragma endregion

// ============================================================================
// SwapChainProcessor — matching MttVDD
// ============================================================================
#pragma region SwapChainProcessor

SwapChainProcessor::SwapChainProcessor(IDDCX_SWAPCHAIN hSwapChain, shared_ptr<Direct3DDevice> Device, HANDLE NewFrameEvent)
    : m_hSwapChain(hSwapChain), m_Device(Device), m_hAvailableBufferEvent(NewFrameEvent)
{
    m_hTerminateEvent.Attach(CreateEvent(nullptr, FALSE, FALSE, nullptr));

    // Immediately create and run the swap-chain processing thread, passing 'this' as the thread parameter
    m_hThread.Attach(CreateThread(nullptr, 0, RunThread, this, 0, nullptr));
}

SwapChainProcessor::~SwapChainProcessor()
{
    // Alert the swap-chain processing thread to terminate
    SetEvent(m_hTerminateEvent.Get());

    if (m_hThread.Get())
    {
        WaitForSingleObject(m_hThread.Get(), INFINITE);
    }
}

DWORD CALLBACK SwapChainProcessor::RunThread(LPVOID Argument)
{
    reinterpret_cast<SwapChainProcessor*>(Argument)->Run();
    return 0;
}

void SwapChainProcessor::Run()
{
    // For improved performance, make use of the Multimedia Class Scheduler Service, which will intelligently
    // prioritize this thread for improved throughput in high CPU-load scenarios.
    DWORD AvTask = 0;
    HANDLE AvTaskHandle = AvSetMmThreadCharacteristicsW(L"Distribution", &AvTask);

    RunCore();

    // Always delete the swap-chain object when swap-chain processing loop terminates in order to kick the system to
    // provide a new swap-chain if necessary.
    if (m_hSwapChain)
    {
        WdfObjectDelete((WDFOBJECT)m_hSwapChain);
        m_hSwapChain = nullptr;
    }

    if (AvTaskHandle)
        AvRevertMmThreadCharacteristics(AvTaskHandle);
}

void SwapChainProcessor::RunCore()
{
    // Get the DXGI device interface
    ComPtr<IDXGIDevice> DxgiDevice;
    HRESULT hr = m_Device->Device.As(&DxgiDevice);
    if (FAILED(hr))
        return;

    if (!m_Device || !m_Device->Device)
        return;

    IDARG_IN_SWAPCHAINSETDEVICE SetDevice = {};
    SetDevice.pDevice = DxgiDevice.Get();

    hr = IddCxSwapChainSetDevice(m_hSwapChain, &SetDevice);
    if (FAILED(hr))
        return;

    // Acquire and release buffers in a loop
    for (;;)
    {
        ComPtr<IDXGIResource> AcquiredBuffer;

        // Matching MttVDD: try v2 buffer acquisition first, fall back to v1
        IDARG_IN_RELEASEANDACQUIREBUFFER2 BufferInArgs = {};
        BufferInArgs.Size = sizeof(BufferInArgs);
        IDXGIResource* pSurface;

        if (IDD_IS_FUNCTION_AVAILABLE(IddCxSwapChainReleaseAndAcquireBuffer2))
        {
            IDARG_OUT_RELEASEANDACQUIREBUFFER2 Buffer = {};
            hr = IddCxSwapChainReleaseAndAcquireBuffer2(m_hSwapChain, &BufferInArgs, &Buffer);
            pSurface = Buffer.MetaData.pSurface;
        }
        else
        {
            IDARG_OUT_RELEASEANDACQUIREBUFFER Buffer = {};
            hr = IddCxSwapChainReleaseAndAcquireBuffer(m_hSwapChain, &Buffer);
            pSurface = Buffer.MetaData.pSurface;
        }

        if (hr == E_PENDING)
        {
            // We must wait for a new buffer
            HANDLE WaitHandles[] =
            {
                m_hAvailableBufferEvent,
                m_hTerminateEvent.Get()
            };
            DWORD WaitResult = WaitForMultipleObjects(ARRAYSIZE(WaitHandles), WaitHandles, FALSE, 100);

            if (WaitResult == WAIT_OBJECT_0 || WaitResult == WAIT_TIMEOUT)
            {
                // New buffer available or timeout — try again
                continue;
            }
            else if (WaitResult == WAIT_OBJECT_0 + 1)
            {
                // Terminate event signaled
                break;
            }
            else
            {
                // Unexpected — exit
                break;
            }
        }
        else if (SUCCEEDED(hr))
        {
            AcquiredBuffer.Attach(pSurface);
            AcquiredBuffer.Reset();
            hr = IddCxSwapChainFinishedProcessingFrame(m_hSwapChain);
            if (FAILED(hr))
                break;
        }
        else
        {
            // The swap-chain was likely abandoned (e.g. DXGI_ERROR_ACCESS_LOST)
            break;
        }
    }
}

#pragma endregion

// ============================================================================
// IndirectDeviceContext — matching MttVDD + registry polling
// ============================================================================
#pragma region IndirectDeviceContext

// dispinfo helper — identical to MttVDD
constexpr DISPLAYCONFIG_VIDEO_SIGNAL_INFO dispinfo(UINT32 h, UINT32 v, UINT32 rn, UINT32 rd)
{
    const UINT32 clock_rate = rn * (v + 4) * (v + 4) / rd + 1000;
    return {
        clock_rate,                                      // pixel clock rate [Hz]
        { clock_rate, v + 4 },                           // fractional horizontal refresh rate [Hz]
        { clock_rate, (v + 4) * (v + 4) },              // fractional vertical refresh rate [Hz]
        { h, v },                                        // (horizontal, vertical) active pixel resolution
        { h + 4, v + 4 },                               // (horizontal, vertical) total pixel resolution
        { { 255, 0 } },                                  // video standard and vsync divider
        DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE
    };
}

IndirectDeviceContext::IndirectDeviceContext(_In_ WDFDEVICE WdfDevice) :
    m_WdfDevice(WdfDevice),
    m_Adapter(nullptr)
{
}

IndirectDeviceContext::~IndirectDeviceContext()
{
    StopRegistryPolling();
    lock_guard<mutex> lock(m_MonitorLock);
    for (auto& mon : m_Monitors)
        if (mon->MonitorObject) IddCxMonitorDeparture(mon->MonitorObject);
    m_Monitors.clear();
    m_ProcessingThread.reset();
}

void IndirectDeviceContext::WriteRegDword(const wchar_t* name, DWORD value)
{
    HKEY hKey;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, ULTRARES_REG_KEY, 0, KEY_SET_VALUE, &hKey) == ERROR_SUCCESS)
    {
        RegSetValueExW(hKey, name, 0, REG_DWORD, (BYTE*)&value, sizeof(value));
        RegCloseKey(hKey);
    }
}

std::shared_ptr<Direct3DDevice> IndirectDeviceContext::GetOrCreateDevice(LUID RenderAdapter)
{
    {
        std::lock_guard<std::mutex> lock(s_DeviceCacheMutex);
        auto it = s_DeviceCache.find(RenderAdapter);
        if (it != s_DeviceCache.end() && it->second)
            return it->second;
    }

    auto Device = make_shared<Direct3DDevice>(RenderAdapter);
    HRESULT hr = Device->Init();
    if (FAILED(hr))
        return nullptr;

    {
        std::lock_guard<std::mutex> lock(s_DeviceCacheMutex);
        s_DeviceCache[RenderAdapter] = Device;
    }

    return Device;
}

void IndirectDeviceContext::InitAdapter()
{
    IDDCX_ADAPTER_CAPS AdapterCaps = {};
    AdapterCaps.Size = sizeof(AdapterCaps);

    // Matching MttVDD: check for FP16 processing capability
    if (IDD_IS_FUNCTION_AVAILABLE(IddCxSwapChainReleaseAndAcquireBuffer2))
    {
        AdapterCaps.Flags = IDDCX_ADAPTER_FLAGS_CAN_PROCESS_FP16;
    }

    // Declare basic feature support for the adapter (required)
    AdapterCaps.MaxMonitorsSupported = MAX_VIRTUAL_MONITORS;
    AdapterCaps.EndPointDiagnostics.Size = sizeof(AdapterCaps.EndPointDiagnostics);
    AdapterCaps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    AdapterCaps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_WIRED_OTHER;

    // UltraRes branding
    AdapterCaps.EndPointDiagnostics.pEndPointFriendlyName = L"UltraRes Virtual Display";
    AdapterCaps.EndPointDiagnostics.pEndPointManufacturerName = L"SammiLucia";
    AdapterCaps.EndPointDiagnostics.pEndPointModelName = L"UltraRes VDD";

    // Declare hardware and firmware versions (required)
    IDDCX_ENDPOINT_VERSION Version = {};
    Version.Size = sizeof(Version);
    Version.MajorVer = 1;
    AdapterCaps.EndPointDiagnostics.pFirmwareVersion = &Version;
    AdapterCaps.EndPointDiagnostics.pHardwareVersion = &Version;

    // Initialize a WDF context that can store a pointer to the device context object
    WDF_OBJECT_ATTRIBUTES Attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&Attr, IndirectDeviceContextWrapper);

    IDARG_IN_ADAPTER_INIT AdapterInit = {};
    AdapterInit.WdfDevice = m_WdfDevice;
    AdapterInit.pCaps = &AdapterCaps;
    AdapterInit.ObjectAttributes = &Attr;

    // Start the initialization of the adapter, which will trigger the AdapterFinishInit callback later
    IDARG_OUT_ADAPTER_INIT AdapterInitOut;
    NTSTATUS Status = IddCxAdapterInitAsync(&AdapterInit, &AdapterInitOut);

    if (NT_SUCCESS(Status))
    {
        // Store a reference to the WDF adapter handle
        m_Adapter = AdapterInitOut.AdapterObject;

        // Store the device context object into the WDF object context
        auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(AdapterInitOut.AdapterObject);
        pContext->pContext = this;
    }
}

void IndirectDeviceContext::FinishInit()
{
    m_AdapterReady = true;

    // Write diagnostic: driver loaded successfully
    HKEY hKey;
    if (RegCreateKeyExW(HKEY_LOCAL_MACHINE, ULTRARES_REG_KEY, 0, nullptr,
        REG_OPTION_NON_VOLATILE, KEY_ALL_ACCESS, nullptr, &hKey, nullptr) == ERROR_SUCCESS)
    {
        DWORD val = 1;
        RegSetValueExW(hKey, L"DriverLoaded", 0, REG_DWORD, (BYTE*)&val, sizeof(val));
        RegCloseKey(hKey);
    }

    // Start registry polling thread instead of creating monitors from config
    StartRegistryPolling();
}

void IndirectDeviceContext::CreateMonitor(unsigned int index)
{
    // Read the requested resolution for this monitor id
    auto requested = ReadRequestedMonitors();
    UINT32 w = 1920, h = 1080, r = 60;
    for (auto& req : requested)
    {
        if (req.Id == index) { w = req.Width; h = req.Height; r = req.RefreshRate; break; }
    }

    // Populate the mode list for this monitor: the requested mode first (it's
    // the preferred one), then any extra resolutions from Modes_N
    // ("WxH;WxH;..."), so games can offer a choice. All at the same refresh.
    g_MonitorModes.clear();
    g_KnownMonitorModes2.clear();
    g_MonitorModes.push_back(make_tuple((int)w, (int)h, (int)r, 1));

    WCHAR modesName[32];
    swprintf_s(modesName, L"Modes_%u", index);
    WCHAR modes[1024] = {};
    DWORD modesSize = sizeof(modes);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, ULTRARES_REG_KEY, modesName, RRF_RT_REG_SZ,
                     nullptr, modes, &modesSize) == ERROR_SUCCESS)
    {
        WCHAR* context = nullptr;
        for (WCHAR* token = wcstok_s(modes, L";", &context); token; token = wcstok_s(nullptr, L";", &context))
        {
            UINT32 mw = 0, mh = 0;
            if (swscanf_s(token, L"%ux%u", &mw, &mh) != 2 || mw < 320 || mh < 200 || mw > 16384 || mh > 16384)
                continue;
            auto mode = make_tuple((int)mw, (int)mh, (int)r, 1);
            if (find(g_MonitorModes.begin(), g_MonitorModes.end(), mode) == g_MonitorModes.end())
                g_MonitorModes.push_back(mode);
        }
    }

    WDF_OBJECT_ATTRIBUTES Attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&Attr, IndirectDeviceContextWrapper);

    IDDCX_MONITOR_INFO MonitorInfo = {};
    MonitorInfo.Size = sizeof(MonitorInfo);
    MonitorInfo.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI;
    MonitorInfo.ConnectorIndex = index;
    MonitorInfo.MonitorDescription.Size = sizeof(MonitorInfo.MonitorDescription);
    MonitorInfo.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    MonitorInfo.MonitorDescription.DataSize = static_cast<UINT>(sizeof(s_BaseEdid));
    MonitorInfo.MonitorDescription.pData = const_cast<BYTE*>(s_BaseEdid);

    // Create a unique container ID for this monitor
    CoCreateGuid(&MonitorInfo.MonitorContainerId);

    IDARG_IN_MONITORCREATE MonitorCreate = {};
    MonitorCreate.ObjectAttributes = &Attr;
    MonitorCreate.pMonitorInfo = &MonitorInfo;

    // Create a monitor object with the specified monitor descriptor
    IDARG_OUT_MONITORCREATE MonitorCreateOut;
    NTSTATUS Status = IddCxMonitorCreate(m_Adapter, &MonitorCreate, &MonitorCreateOut);
    if (!NT_SUCCESS(Status))
    {
        WriteRegDword(L"LastError", (DWORD)Status);
        WriteRegDword(L"LastErrorStage", 1);
        return;
    }

    // Associate the monitor with this device context
    auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(MonitorCreateOut.MonitorObject);
    pContext->pContext = this;

    // Tell the OS that the monitor has been plugged in
    IDARG_OUT_MONITORARRIVAL ArrivalOut;
    Status = IddCxMonitorArrival(MonitorCreateOut.MonitorObject, &ArrivalOut);
    if (!NT_SUCCESS(Status))
    {
        WriteRegDword(L"LastError", (DWORD)Status);
        WriteRegDword(L"LastErrorStage", 2);
        return;
    }

    // Track the monitor
    auto mon = make_unique<MonitorContext>();
    mon->Id = index;
    mon->Width = w;
    mon->Height = h;
    mon->RefreshRate = r;
    mon->MonitorObject = MonitorCreateOut.MonitorObject;
    m_Monitors.push_back(move(mon));
}

void IndirectDeviceContext::AssignSwapChain(IDDCX_MONITOR& Monitor, IDDCX_SWAPCHAIN SwapChain, LUID RenderAdapter, HANDLE NewFrameEvent)
{
    UNREFERENCED_PARAMETER(Monitor);

    // Properly wait for existing thread to complete before creating new one
    if (m_ProcessingThread)
    {
        m_ProcessingThread.reset();
    }

    auto Device = GetOrCreateDevice(RenderAdapter);
    if (!Device)
    {
        WdfObjectDelete(SwapChain);
        return;
    }

    m_ProcessingThread.reset(new SwapChainProcessor(SwapChain, Device, NewFrameEvent));
}

void IndirectDeviceContext::UnassignSwapChain()
{
    m_ProcessingThread.reset();
}

MonitorContext* IndirectDeviceContext::FindMonitorByObject(IDDCX_MONITOR obj)
{
    for (auto& mon : m_Monitors)
        if (mon->MonitorObject == obj) return mon.get();
    return nullptr;
}

MonitorContext* IndirectDeviceContext::FindMonitor(UINT32 id)
{
    for (auto& mon : m_Monitors)
        if (mon->Id == id) return mon.get();
    return nullptr;
}

#pragma endregion

// ============================================================================
// Registry polling
// ============================================================================
#pragma region RegistryPolling

void IndirectDeviceContext::StartRegistryPolling()
{
    if (m_hPollThread) return;
    m_hStopEvent = CreateEvent(nullptr, TRUE, FALSE, nullptr);
    m_hPollThread = CreateThread(nullptr, 0, RegistryPollThread, this, 0, nullptr);
}

void IndirectDeviceContext::StopRegistryPolling()
{
    if (m_hStopEvent) SetEvent(m_hStopEvent);
    if (m_hPollThread)
    {
        WaitForSingleObject(m_hPollThread, 3000);
        CloseHandle(m_hPollThread);
        m_hPollThread = nullptr;
    }
    if (m_hStopEvent)
    {
        CloseHandle(m_hStopEvent);
        m_hStopEvent = nullptr;
    }
}

DWORD CALLBACK IndirectDeviceContext::RegistryPollThread(LPVOID arg)
{
    auto* self = reinterpret_cast<IndirectDeviceContext*>(arg);
    while (WaitForSingleObject(self->m_hStopEvent, REGISTRY_POLL_MS) == WAIT_TIMEOUT)
        self->PollRegistryAndSync();
    return 0;
}

vector<RequestedMonitor> IndirectDeviceContext::ReadRequestedMonitors()
{
    vector<RequestedMonitor> result;
    HKEY hKey;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, ULTRARES_REG_KEY, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
        return result;

    for (DWORD i = 0; ; i++)
    {
        WCHAR valueName[64] = {};
        DWORD nameLen = 64;
        WCHAR data[64] = {};
        DWORD dataSize = sizeof(data);
        DWORD type = 0;

        if (RegEnumValueW(hKey, i, valueName, &nameLen, nullptr, &type, (BYTE*)data, &dataSize) != ERROR_SUCCESS)
            break;
        if (type != REG_SZ) continue;
        if (wcsncmp(valueName, L"Monitor_", 8) != 0) continue;

        UINT32 id = (UINT32)_wtoi(valueName + 8);
        UINT32 w = 0, h = 0, r = 0;
        if (swscanf_s(data, L"%ux%ux%u", &w, &h, &r) == 3 && w > 0 && h > 0 && r > 0)
            result.push_back({ id, w, h, r });
    }
    RegCloseKey(hKey);
    return result;
}

void IndirectDeviceContext::PollRegistryAndSync()
{
    if (!m_AdapterReady) return;

    auto requested = ReadRequestedMonitors();
    lock_guard<mutex> lock(m_MonitorLock);

    // Destroy monitors no longer requested
    for (auto it = m_Monitors.begin(); it != m_Monitors.end(); )
    {
        bool found = false;
        for (auto& req : requested)
            if (req.Id == (*it)->Id) { found = true; break; }
        if (!found)
        {
            if ((*it)->MonitorObject) IddCxMonitorDeparture((*it)->MonitorObject);
            it = m_Monitors.erase(it);
        }
        else
            ++it;
    }

    // Create newly requested monitors
    for (auto& req : requested)
    {
        if (FindMonitor(req.Id)) continue;
        if (m_Monitors.size() >= MAX_VIRTUAL_MONITORS) break;
        CreateMonitor(req.Id);
    }
}

void IndirectDeviceContext::DestroyMonitor(UINT32 id)
{
    for (auto it = m_Monitors.begin(); it != m_Monitors.end(); ++it)
    {
        if ((*it)->Id == id)
        {
            if ((*it)->MonitorObject) IddCxMonitorDeparture((*it)->MonitorObject);
            m_Monitors.erase(it);
            return;
        }
    }
}

#pragma endregion

// ============================================================================
// DDI Callbacks — matching MttVDD patterns
// ============================================================================
#pragma region DDI Callbacks

// Helper: create target mode from fundamental attributes (matching MttVDD)
static void CreateTargetMode(DISPLAYCONFIG_VIDEO_SIGNAL_INFO& Mode, UINT Width, UINT Height, UINT VSyncNum, UINT VSyncDen)
{
    Mode.totalSize.cx = Mode.activeSize.cx = Width;
    Mode.totalSize.cy = Mode.activeSize.cy = Height;
    Mode.AdditionalSignalInfo.vSyncFreqDivider = 1;
    Mode.AdditionalSignalInfo.videoStandard = 255;
    Mode.vSyncFreq.Numerator = VSyncNum;
    Mode.vSyncFreq.Denominator = VSyncDen;
    Mode.hSyncFreq.Numerator = VSyncNum * Height;
    Mode.hSyncFreq.Denominator = VSyncDen;
    Mode.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    Mode.pixelRate = (UINT64)VSyncNum * Width * Height / VSyncDen;
}

static void CreateTargetMode(IDDCX_TARGET_MODE& Mode, UINT Width, UINT Height, UINT VSyncNum, UINT VSyncDen)
{
    Mode.Size = sizeof(Mode);
    CreateTargetMode(Mode.TargetVideoSignalInfo.targetVideoSignalInfo, Width, Height, VSyncNum, VSyncDen);
}

static void CreateTargetMode2(IDDCX_TARGET_MODE2& Mode, UINT Width, UINT Height, UINT VSyncNum, UINT VSyncDen)
{
    Mode.Size = sizeof(Mode);
    // SDR 8-bit RGB only — no HDR/color space complexity
    Mode.BitsPerComponent.Rgb = IDDCX_BITS_PER_COMPONENT_8;
    CreateTargetMode(Mode.TargetVideoSignalInfo.targetVideoSignalInfo, Width, Height, VSyncNum, VSyncDen);
}

// ---- AdapterInitFinished ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverAdapterInitFinished(IDDCX_ADAPTER AdapterObject, const IDARG_IN_ADAPTER_INIT_FINISHED* pInArgs)
{
    auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(AdapterObject);
    if (NT_SUCCESS(pInArgs->AdapterInitStatus))
    {
        pContext->pContext->FinishInit();
    }
    return STATUS_SUCCESS;
}

// ---- AdapterCommitModes (v1) ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverAdapterCommitModes(IDDCX_ADAPTER AdapterObject, const IDARG_IN_COMMITMODES* pInArgs)
{
    UNREFERENCED_PARAMETER(AdapterObject);
    UNREFERENCED_PARAMETER(pInArgs);
    return STATUS_SUCCESS;
}

// ---- ParseMonitorDescription (v1) ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverParseMonitorDescription(const IDARG_IN_PARSEMONITORDESCRIPTION* pInArgs, IDARG_OUT_PARSEMONITORDESCRIPTION* pOutArgs)
{
    // Matching MttVDD: use dispinfo() to generate modes from g_MonitorModes
    g_KnownMonitorModes2.clear();
    for (size_t i = 0; i < g_MonitorModes.size(); i++)
    {
        g_KnownMonitorModes2.push_back(dispinfo(
            std::get<0>(g_MonitorModes[i]),
            std::get<1>(g_MonitorModes[i]),
            std::get<2>(g_MonitorModes[i]),
            std::get<3>(g_MonitorModes[i])));
    }

    pOutArgs->MonitorModeBufferOutputCount = (UINT)g_MonitorModes.size();

    if (pInArgs->MonitorModeBufferInputCount < g_MonitorModes.size())
    {
        // Return success if there was no buffer, since the caller was only asking for a count of modes
        return (pInArgs->MonitorModeBufferInputCount > 0) ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;
    }
    else
    {
        // Copy the known modes to the output buffer
        for (DWORD ModeIndex = 0; ModeIndex < g_MonitorModes.size(); ModeIndex++)
        {
            pInArgs->pMonitorModes[ModeIndex].Size = sizeof(IDDCX_MONITOR_MODE);
            pInArgs->pMonitorModes[ModeIndex].Origin = IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR;
            pInArgs->pMonitorModes[ModeIndex].MonitorVideoSignalInfo = g_KnownMonitorModes2[ModeIndex];
        }

        // Set the preferred mode as represented in the EDID
        pOutArgs->PreferredMonitorModeIdx = 0;
        return STATUS_SUCCESS;
    }
}

// ---- MonitorGetDefaultModes ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverMonitorGetDefaultModes(IDDCX_MONITOR MonitorObject, const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* pInArgs, IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* pOutArgs)
{
    UNREFERENCED_PARAMETER(MonitorObject);
    UNREFERENCED_PARAMETER(pInArgs);
    UNREFERENCED_PARAMETER(pOutArgs);

    // Should never be called since we create monitors with a known EDID
    return STATUS_NOT_IMPLEMENTED;
}

// ---- MonitorQueryTargetModes (v1) ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverMonitorQueryModes(IDDCX_MONITOR MonitorObject, const IDARG_IN_QUERYTARGETMODES* pInArgs, IDARG_OUT_QUERYTARGETMODES* pOutArgs)
{
    UNREFERENCED_PARAMETER(MonitorObject);

    vector<IDDCX_TARGET_MODE> TargetModes(g_MonitorModes.size());

    for (size_t i = 0; i < g_MonitorModes.size(); i++)
    {
        CreateTargetMode(TargetModes[i],
            std::get<0>(g_MonitorModes[i]),
            std::get<1>(g_MonitorModes[i]),
            std::get<2>(g_MonitorModes[i]),
            std::get<3>(g_MonitorModes[i]));
    }

    pOutArgs->TargetModeBufferOutputCount = (UINT)TargetModes.size();

    if (pInArgs->TargetModeBufferInputCount >= TargetModes.size())
    {
        copy(TargetModes.begin(), TargetModes.end(), pInArgs->pTargetModes);
    }

    return STATUS_SUCCESS;
}

// ---- MonitorAssignSwapChain ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverMonitorAssignSwapChain(IDDCX_MONITOR MonitorObject, const IDARG_IN_SETSWAPCHAIN* pInArgs)
{
    auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(MonitorObject);
    pContext->pContext->AssignSwapChain(MonitorObject, pInArgs->hSwapChain, pInArgs->RenderAdapterLuid, pInArgs->hNextSurfaceAvailable);
    return STATUS_SUCCESS;
}

// ---- MonitorUnassignSwapChain ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverMonitorUnassignSwapChain(IDDCX_MONITOR MonitorObject)
{
    auto* pContext = WdfObjectGet_IndirectDeviceContextWrapper(MonitorObject);
    pContext->pContext->UnassignSwapChain();
    return STATUS_SUCCESS;
}

// ============================================================================
// v2 Callbacks (IddCx 1.10+) — matching MttVDD
// ============================================================================

// ---- AdapterQueryTargetInfo ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverEvtIddCxAdapterQueryTargetInfo(
    IDDCX_ADAPTER AdapterObject,
    IDARG_IN_QUERYTARGET_INFO* pInArgs,
    IDARG_OUT_QUERYTARGET_INFO* pOutArgs
)
{
    UNREFERENCED_PARAMETER(AdapterObject);
    UNREFERENCED_PARAMETER(pInArgs);

    // SDR only — no HDR/wide color space
    pOutArgs->TargetCaps = (IDDCX_TARGET_CAPS)0;
    pOutArgs->DitheringSupport.Rgb = IDDCX_BITS_PER_COMPONENT_8;

    return STATUS_SUCCESS;
}

// ---- MonitorSetDefaultHdrMetadata ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverEvtIddCxMonitorSetDefaultHdrMetadata(
    IDDCX_MONITOR MonitorObject,
    const IDARG_IN_MONITOR_SET_DEFAULT_HDR_METADATA* pInArgs
)
{
    UNREFERENCED_PARAMETER(MonitorObject);
    UNREFERENCED_PARAMETER(pInArgs);

    // No HDR — just acknowledge
    return STATUS_SUCCESS;
}

// ---- ParseMonitorDescription2 ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverEvtIddCxParseMonitorDescription2(
    const IDARG_IN_PARSEMONITORDESCRIPTION2* pInArgs,
    IDARG_OUT_PARSEMONITORDESCRIPTION* pOutArgs
)
{
    // Matching MttVDD: use dispinfo() to generate modes from g_MonitorModes
    g_KnownMonitorModes2.clear();
    for (size_t i = 0; i < g_MonitorModes.size(); i++)
    {
        g_KnownMonitorModes2.push_back(dispinfo(
            std::get<0>(g_MonitorModes[i]),
            std::get<1>(g_MonitorModes[i]),
            std::get<2>(g_MonitorModes[i]),
            std::get<3>(g_MonitorModes[i])));
    }

    pOutArgs->MonitorModeBufferOutputCount = (UINT)g_MonitorModes.size();

    if (pInArgs->MonitorModeBufferInputCount < g_MonitorModes.size())
    {
        return (pInArgs->MonitorModeBufferInputCount > 0) ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;
    }
    else
    {
        if (pInArgs->pMonitorModes == nullptr)
            return STATUS_INVALID_PARAMETER;

        for (DWORD ModeIndex = 0; ModeIndex < g_MonitorModes.size(); ModeIndex++)
        {
            pInArgs->pMonitorModes[ModeIndex].Size = sizeof(IDDCX_MONITOR_MODE2);
            pInArgs->pMonitorModes[ModeIndex].Origin = IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR;
            pInArgs->pMonitorModes[ModeIndex].MonitorVideoSignalInfo = g_KnownMonitorModes2[ModeIndex];
            // SDR 8-bit RGB only
            pInArgs->pMonitorModes[ModeIndex].BitsPerComponent.Rgb = IDDCX_BITS_PER_COMPONENT_8;
        }

        pOutArgs->PreferredMonitorModeIdx = 0;
        return STATUS_SUCCESS;
    }
}

// ---- MonitorQueryTargetModes2 ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverEvtIddCxMonitorQueryTargetModes2(
    IDDCX_MONITOR MonitorObject,
    const IDARG_IN_QUERYTARGETMODES2* pInArgs,
    IDARG_OUT_QUERYTARGETMODES* pOutArgs
)
{
    UNREFERENCED_PARAMETER(MonitorObject);

    vector<IDDCX_TARGET_MODE2> TargetModes(g_MonitorModes.size());

    for (size_t i = 0; i < g_MonitorModes.size(); i++)
    {
        CreateTargetMode2(TargetModes[i],
            std::get<0>(g_MonitorModes[i]),
            std::get<1>(g_MonitorModes[i]),
            std::get<2>(g_MonitorModes[i]),
            std::get<3>(g_MonitorModes[i]));
    }

    pOutArgs->TargetModeBufferOutputCount = (UINT)TargetModes.size();

    if (pInArgs->TargetModeBufferInputCount >= TargetModes.size())
    {
        copy(TargetModes.begin(), TargetModes.end(), pInArgs->pTargetModes);
    }

    return STATUS_SUCCESS;
}

// ---- AdapterCommitModes2 ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverEvtIddCxAdapterCommitModes2(
    IDDCX_ADAPTER AdapterObject,
    const IDARG_IN_COMMITMODES2* pInArgs
)
{
    UNREFERENCED_PARAMETER(AdapterObject);
    UNREFERENCED_PARAMETER(pInArgs);
    return STATUS_SUCCESS;
}

// ---- MonitorSetGammaRamp ----
_Use_decl_annotations_
NTSTATUS VirtualDisplayDriverEvtIddCxMonitorSetGammaRamp(
    IDDCX_MONITOR MonitorObject,
    const IDARG_IN_SET_GAMMARAMP* pInArgs
)
{
    UNREFERENCED_PARAMETER(MonitorObject);
    UNREFERENCED_PARAMETER(pInArgs);
    return STATUS_SUCCESS;
}

#pragma endregion
