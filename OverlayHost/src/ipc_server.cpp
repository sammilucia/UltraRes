#include "ipc_server.h"
#include "logger.h"
#include <cstring>
#include <iostream>

// How long to wait for the app to connect before giving up
static constexpr DWORD kConnectTimeoutMs = 15000;

// ---------------------------------------------------------------------------
// OverlappedIo — the pipe is opened for overlapped I/O so the read thread's
// pending ReadFile doesn't block writes from other threads (synchronous I/O
// on one handle is serialized). Each call still waits for completion.
// ---------------------------------------------------------------------------

static bool OverlappedIo(HANDLE pipe, bool write, void* buffer, DWORD size, DWORD& transferred)
{
    OVERLAPPED ov{};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent)
        return false;

    BOOL ok = write ? WriteFile(pipe, buffer, size, nullptr, &ov)
                    : ReadFile(pipe, buffer, size, nullptr, &ov);
    if (!ok && GetLastError() != ERROR_IO_PENDING) {
        CloseHandle(ov.hEvent);
        return false;
    }
    ok = GetOverlappedResult(pipe, &ov, &transferred, TRUE);
    CloseHandle(ov.hEvent);
    return ok != FALSE;
}

// ---------------------------------------------------------------------------
// Construction / Destruction
// ---------------------------------------------------------------------------

IpcServer::IpcServer(const std::string& pipeName, IpcCommandHandler handler)
    : m_pipeName(pipeName)
    , m_handler(std::move(handler))
{
}

IpcServer::~IpcServer()
{
    Stop();
}

// ---------------------------------------------------------------------------
// Start — create named pipe, wait for client, launch read thread
// ---------------------------------------------------------------------------

bool IpcServer::Start()
{
    std::string fullPath = "\\\\.\\pipe\\" + m_pipeName;
    Logger::Info("IPC", "Creating named pipe: %s", fullPath.c_str());

    m_pipe = CreateNamedPipeA(
        fullPath.c_str(),
        PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
        1,          // max instances
        4096,       // out buffer
        4096,       // in buffer
        0,          // default timeout
        nullptr     // default security
    );
    if (m_pipe == INVALID_HANDLE_VALUE) {
        Logger::Error("IPC", "CreateNamedPipe failed, error=%lu", GetLastError());
        std::cerr << "IpcServer: CreateNamedPipe failed, error=" << GetLastError() << "\n";
        return false;
    }

    // Block until the C# client connects.
    Logger::Info("IPC", "Waiting for client to connect...");
    OVERLAPPED ov{};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    bool connected = false;
    if (ConnectNamedPipe(m_pipe, &ov)) {
        connected = true;
    } else {
        DWORD err = GetLastError();
        if (err == ERROR_PIPE_CONNECTED) {
            connected = true;
        } else if (err == ERROR_IO_PENDING) {
            if (WaitForSingleObject(ov.hEvent, kConnectTimeoutMs) == WAIT_OBJECT_0) {
                DWORD unused = 0;
                connected = GetOverlappedResult(m_pipe, &ov, &unused, FALSE) != FALSE;
            } else {
                CancelIoEx(m_pipe, &ov);
                DWORD unused = 0;
                GetOverlappedResult(m_pipe, &ov, &unused, TRUE);
                Logger::Error("IPC", "No client connected within %lu ms", kConnectTimeoutMs);
            }
        }
    }
    CloseHandle(ov.hEvent);

    if (!connected) {
        Logger::Error("IPC", "ConnectNamedPipe failed, error=%lu", GetLastError());
        CloseHandle(m_pipe);
        m_pipe = INVALID_HANDLE_VALUE;
        return false;
    }

    m_running.store(true);
    m_readThread = std::thread(&IpcServer::ReadLoop, this);
    Logger::Info("IPC", "Client connected, read loop started");
    return true;
}

// ---------------------------------------------------------------------------
// Stop — signal the read loop to exit and clean up
// ---------------------------------------------------------------------------

void IpcServer::Stop()
{
    Logger::Info("IPC", "Stop requested");
    m_running.store(false);

    // Abort the read thread's pending ReadFile
    if (m_pipe != INVALID_HANDLE_VALUE) {
        CancelIoEx(m_pipe, nullptr);
    }

    if (m_readThread.joinable()) {
        m_readThread.join();
    }

    if (m_pipe != INVALID_HANDLE_VALUE) {
        DisconnectNamedPipe(m_pipe);
        CloseHandle(m_pipe);
        m_pipe = INVALID_HANDLE_VALUE;
    }
}

// ---------------------------------------------------------------------------
// IsDisconnected
// ---------------------------------------------------------------------------

bool IpcServer::IsDisconnected() const
{
    return m_disconnected.load();
}

// ---------------------------------------------------------------------------
// Send helpers (thread-safe)
// ---------------------------------------------------------------------------

bool IpcServer::SendReady()
{
    return SendMessage(IpcMessageType::StatusReady);
}

bool IpcServer::SendShuttingDown()
{
    return SendMessage(IpcMessageType::StatusShuttingDown);
}

bool IpcServer::SendError(IpcErrorCode code, const std::string& message)
{
    std::vector<uint8_t> payload(4 + message.size());
    uint32_t codeVal = static_cast<uint32_t>(code);
    payload[0] = static_cast<uint8_t>(codeVal);
    payload[1] = static_cast<uint8_t>(codeVal >> 8);
    payload[2] = static_cast<uint8_t>(codeVal >> 16);
    payload[3] = static_cast<uint8_t>(codeVal >> 24);
    std::memcpy(payload.data() + 4, message.data(), message.size());
    return SendMessage(IpcMessageType::StatusError, payload);
}

bool IpcServer::SendCaptureLost()
{
    return SendMessage(IpcMessageType::StatusCaptureLost);
}

// ---------------------------------------------------------------------------
// SendMessage — serialize and write a length-prefixed message (thread-safe)
// ---------------------------------------------------------------------------

bool IpcServer::SendMessage(IpcMessageType type, const std::vector<uint8_t>& payload)
{
    if (m_pipe == INVALID_HANDLE_VALUE)
        return false;

    Logger::Info("IPC", "Sending message type=0x%04X, payload=%zu bytes",
                 static_cast<uint16_t>(type), payload.size());

    // Wire format: [4B length LE][2B type LE][payload]
    uint32_t bodyLen = static_cast<uint32_t>(2 + payload.size());
    uint16_t typeVal = static_cast<uint16_t>(type);

    std::vector<uint8_t> buf(4 + 2 + payload.size());
    // Length (uint32 LE)
    buf[0] = static_cast<uint8_t>(bodyLen);
    buf[1] = static_cast<uint8_t>(bodyLen >> 8);
    buf[2] = static_cast<uint8_t>(bodyLen >> 16);
    buf[3] = static_cast<uint8_t>(bodyLen >> 24);
    // Type (uint16 LE)
    buf[4] = static_cast<uint8_t>(typeVal);
    buf[5] = static_cast<uint8_t>(typeVal >> 8);
    // Payload
    if (!payload.empty()) {
        std::memcpy(buf.data() + 6, payload.data(), payload.size());
    }

    std::lock_guard<std::mutex> lock(m_writeMutex);
    DWORD written = 0;
    bool ok = OverlappedIo(m_pipe, true, buf.data(), static_cast<DWORD>(buf.size()), written);
    if (!ok || written != buf.size()) {
        Logger::Error("IPC", "WriteFile failed or incomplete (written=%lu, expected=%zu)",
                      written, buf.size());
        m_disconnected.store(true);
        return false;
    }
    Logger::Info("IPC", "Message sent successfully");
    return true;
}

// ---------------------------------------------------------------------------
// ReadLoop — background thread: read and dispatch incoming messages
// ---------------------------------------------------------------------------

void IpcServer::ReadLoop()
{
    Logger::Info("IPC", "Read loop started");
    while (m_running.load()) {
        // 1. Read 4-byte length prefix
        uint8_t lenBuf[4];
        if (!ReadExact(lenBuf, 4))
            break;

        uint32_t bodyLen = static_cast<uint32_t>(lenBuf[0])
                         | (static_cast<uint32_t>(lenBuf[1]) << 8)
                         | (static_cast<uint32_t>(lenBuf[2]) << 16)
                         | (static_cast<uint32_t>(lenBuf[3]) << 24);

        if (bodyLen < 2) {
            std::cerr << "IpcServer: malformed message, bodyLen=" << bodyLen << "\n";
            continue;
        }

        if (bodyLen > 1024 * 1024) {
            std::cerr << "IpcServer: message too large (" << bodyLen << " bytes), disconnecting\n";
            break;
        }

        // 2. Read body (type + payload)
        std::vector<uint8_t> body(bodyLen);
        if (!ReadExact(body.data(), bodyLen))
            break;

        // 3. Parse type
        uint16_t typeVal = static_cast<uint16_t>(body[0])
                         | (static_cast<uint16_t>(body[1]) << 8);

        // 4. Build message and dispatch
        IpcMessage msg;
        msg.type = static_cast<IpcMessageType>(typeVal);
        if (bodyLen > 2) {
            msg.payload.assign(body.begin() + 2, body.end());
        }

        if (m_handler) {
            m_handler(msg);
        }
    }

    Logger::Info("IPC", "Read loop exited, marking disconnected");
    m_disconnected.store(true);
}

// ---------------------------------------------------------------------------
// ReadExact — read exactly `size` bytes from the pipe
// ---------------------------------------------------------------------------

bool IpcServer::ReadExact(void* buffer, DWORD size)
{
    auto* ptr = static_cast<uint8_t*>(buffer);
    DWORD remaining = size;

    while (remaining > 0) {
        DWORD bytesRead = 0;
        bool ok = OverlappedIo(m_pipe, false, ptr, remaining, bytesRead);
        if (!ok || bytesRead == 0) {
            return false;
        }
        ptr += bytesRead;
        remaining -= bytesRead;
    }
    return true;
}
