namespace UltraRes.Models;

public enum IpcMessageType : ushort
{
    // App → Host
    CmdShutdown = 0x0001,
    CmdUpdateParams = 0x0002,

    // Host → App
    StatusReady = 0x0010,
    StatusShuttingDown = 0x0011,
    StatusError = 0x0012,
    StatusCaptureLost = 0x0013,

    // 0x00F0–0x00FF reserved for future frame rate limiting
}

public record IpcMessage(IpcMessageType Type, byte[] Payload);
