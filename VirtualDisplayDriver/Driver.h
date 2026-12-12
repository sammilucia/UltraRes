/*
 * UltraRes Virtual Display Driver
 * IddCx UMDF indirect display driver for on-demand virtual monitors.
 * Based on the proven Virtual-Display-Driver (MttVDD) architecture.
 * Communication via registry: HKLM\SOFTWARE\UltraRes\VirtualDisplay
 *
 * Copyright (c) SammiLucia — MIT License
 */
#pragma once

#define NOMINMAX
#include <windows.h>
#include <bugcodes.h>
#include <wudfwdm.h>
#include <wdf.h>
#include <IddCx.h>

#include <dxgi1_5.h>
#include <d3d11_2.h>
#include <avrt.h>
#include <wrl.h>

#include <memory>
#include <vector>
#include <map>
#include <mutex>
#include <string>

#include "Trace.h"

// Registry key for communication with the C# app
#define ULTRARES_REG_KEY L"SOFTWARE\\UltraRes\\VirtualDisplay"

constexpr UINT32 REGISTRY_POLL_MS   = 500;
constexpr UINT32 MAX_VIRTUAL_MONITORS = 4;

namespace Microsoft
{
    namespace WRL
    {
        namespace Wrappers
        {
            // Adds a wrapper for thread handles to the existing set of WRL handle wrapper classes
            typedef HandleT<HandleTraits::HANDLENullTraits> Thread;
        }
    }
}

namespace Microsoft
{
    namespace IndirectDisp
    {
        /// <summary>
        /// Manages the creation and lifetime of a Direct3D render device.
        /// </summary>
        struct Direct3DDevice
        {
            Direct3DDevice(LUID AdapterLuid);
            Direct3DDevice();
            HRESULT Init();

            LUID AdapterLuid;
            Microsoft::WRL::ComPtr<IDXGIFactory5> DxgiFactory;
            Microsoft::WRL::ComPtr<IDXGIAdapter1> Adapter;
            Microsoft::WRL::ComPtr<ID3D11Device> Device;
            Microsoft::WRL::ComPtr<ID3D11DeviceContext> DeviceContext;
        };

        /// <summary>
        /// Manages a thread that consumes buffers from an indirect display swap-chain object.
        /// </summary>
        class SwapChainProcessor
        {
        public:
            SwapChainProcessor(IDDCX_SWAPCHAIN hSwapChain, std::shared_ptr<Direct3DDevice> Device, HANDLE NewFrameEvent);
            ~SwapChainProcessor();

        private:
            static DWORD CALLBACK RunThread(LPVOID Argument);
            void Run();
            void RunCore();

        public:
            IDDCX_SWAPCHAIN m_hSwapChain;
            std::shared_ptr<Direct3DDevice> m_Device;
            HANDLE m_hAvailableBufferEvent;
            Microsoft::WRL::Wrappers::Thread m_hThread;
            Microsoft::WRL::Wrappers::Event m_hTerminateEvent;
        };

        /// <summary>
        /// Custom comparator for LUID to be used in std::map
        /// </summary>
        struct LuidComparator
        {
            bool operator()(const LUID& a, const LUID& b) const
            {
                if (a.HighPart != b.HighPart)
                    return a.HighPart < b.HighPart;
                return a.LowPart < b.LowPart;
            }
        };

        /// <summary>
        /// Per-monitor tracking state.
        /// </summary>
        struct MonitorContext
        {
            UINT32 Id;
            UINT32 Width;
            UINT32 Height;
            UINT32 RefreshRate;
            IDDCX_MONITOR MonitorObject;
            std::unique_ptr<SwapChainProcessor> SwapChain;
        };

        /// <summary>
        /// A requested monitor parsed from the registry.
        /// </summary>
        struct RequestedMonitor
        {
            UINT32 Id;
            UINT32 Width;
            UINT32 Height;
            UINT32 RefreshRate;
        };

        /// <summary>
        /// Provides the indirect display driver implementation.
        /// </summary>
        class IndirectDeviceContext
        {
        public:
            IndirectDeviceContext(_In_ WDFDEVICE WdfDevice);
            virtual ~IndirectDeviceContext();

            void InitAdapter();
            void FinishInit();

            void CreateMonitor(unsigned int index);

            void AssignSwapChain(IDDCX_MONITOR& Monitor, IDDCX_SWAPCHAIN SwapChain, LUID RenderAdapter, HANDLE NewFrameEvent);
            void UnassignSwapChain();

            // Registry polling
            void StartRegistryPolling();
            void StopRegistryPolling();

            // Public for callbacks
            MonitorContext* FindMonitorByObject(IDDCX_MONITOR obj);

        protected:
            WDFDEVICE m_WdfDevice;
            IDDCX_ADAPTER m_Adapter;

        private:
            std::mutex m_MonitorLock;
            std::vector<std::unique_ptr<MonitorContext>> m_Monitors;
            std::unique_ptr<SwapChainProcessor> m_ProcessingThread;

            HANDLE m_hPollThread = nullptr;
            HANDLE m_hStopEvent  = nullptr;
            bool   m_AdapterReady = false;

            static DWORD CALLBACK RegistryPollThread(LPVOID arg);
            void PollRegistryAndSync();
            std::vector<RequestedMonitor> ReadRequestedMonitors();
            void DestroyMonitor(UINT32 id);
            MonitorContext* FindMonitor(UINT32 id);

            // D3D device cache (matching MttVDD pattern)
            static std::map<LUID, std::shared_ptr<Direct3DDevice>, LuidComparator> s_DeviceCache;
            static std::mutex s_DeviceCacheMutex;
            static std::shared_ptr<Direct3DDevice> GetOrCreateDevice(LUID RenderAdapter);

            // Registry diagnostics
            void WriteRegDword(const wchar_t* name, DWORD value);
        };
    }
}
