#pragma once

#include <atomic>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include <windows.h>

// ---------------------------------------------------------------------------
// IPC message type IDs (must match C# IpcMessageType enum)
// ---------------------------------------------------------------------------

enum class IpcMessageType : uint16_t {
    // App -> Host
    CmdShutdown     = 0x0001,
    CmdUpdateParams = 0x0002,

    // Host -> App
    StatusReady        = 0x0010,
    StatusShuttingDown = 0x0011,
    StatusError        = 0x0012,
    StatusCaptureLost  = 0x0013,
};

// ---------------------------------------------------------------------------
// IPC error codes sent in STATUS_ERROR payload
// ---------------------------------------------------------------------------

enum class IpcErrorCode : uint32_t {
    WgcInitFailed          = 1,
    DxgiDuplicationFailed  = 2,
    BothCaptureFailed      = 3,
    D3d11DeviceCreation    = 4,
    ShaderCompilation      = 5,
    SwapChainCreation      = 6,
    TargetWindowNotFound   = 7,
};

// ---------------------------------------------------------------------------
// Parsed IPC message
// ---------------------------------------------------------------------------

struct IpcMessage {
    IpcMessageType          type;
    std::vector<uint8_t>    payload;
};

// ---------------------------------------------------------------------------
// Callback type for received commands
// ---------------------------------------------------------------------------

using IpcCommandHandler = std::function<void(const IpcMessage&)>;

// ---------------------------------------------------------------------------
// IpcServer — named pipe server for communication with the C# app
// ---------------------------------------------------------------------------

class IpcServer {
public:
    explicit IpcServer(const std::string& pipeName, IpcCommandHandler handler);
    ~IpcServer();

    IpcServer(const IpcServer&) = delete;
    IpcServer& operator=(const IpcServer&) = delete;

    // Start the server: create pipe, wait for client, begin read loop.
    // Returns false if pipe creation fails.
    bool Start();

    // Request a clean shutdown of the read loop.
    void Stop();

    // Thread-safe message sending.
    bool SendReady();
    bool SendShuttingDown();
    bool SendError(IpcErrorCode code, const std::string& message);
    bool SendCaptureLost();

    // Returns true when the client has disconnected.
    bool IsDisconnected() const;

private:
    bool SendMessage(IpcMessageType type, const std::vector<uint8_t>& payload = {});
    void ReadLoop();
    bool ReadExact(void* buffer, DWORD size);

    std::string         m_pipeName;
    IpcCommandHandler   m_handler;
    HANDLE              m_pipe = INVALID_HANDLE_VALUE;
    std::thread         m_readThread;
    std::atomic<bool>   m_running{false};
    std::atomic<bool>   m_disconnected{false};
    std::mutex          m_writeMutex;  // guards pipe writes
};
