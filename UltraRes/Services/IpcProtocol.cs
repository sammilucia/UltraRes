using System;
using System.Buffers.Binary;
using UltraRes.Models;

namespace UltraRes.Services;

public static class IpcProtocol
{
    /// <summary>
    /// Serializes an IpcMessage to the wire format:
    /// [Length 4B LE] [Type 2B LE] [Payload varlen]
    /// Length = 2 + payload.Length (bytes after the length field).
    /// </summary>
    public static byte[] Serialize(IpcMessage msg)
    {
        int payloadLen = msg.Payload?.Length ?? 0;
        int totalLen = 4 + 2 + payloadLen;
        byte[] buf = new byte[totalLen];

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)(2 + payloadLen));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)msg.Type);

        if (payloadLen > 0)
            msg.Payload.AsSpan().CopyTo(buf.AsSpan(6));

        return buf;
    }

    /// <summary>
    /// Deserializes a complete wire-format message (length prefix + body).
    /// Returns null if the data is malformed or too short.
    /// </summary>
    public static IpcMessage? Deserialize(byte[] data)
    {
        if (data is null || data.Length < 6)
            return null;

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));

        if (length < 2 || data.Length < 4 + (int)length)
            return null;

        return DeserializeBody(data.AsSpan(4, (int)length).ToArray());
    }

    /// <summary>
    /// Deserializes just the body (type + payload) when the length prefix
    /// has already been consumed from the stream.
    /// Returns null if body is too short (less than 2 bytes).
    /// </summary>
    public static IpcMessage? DeserializeBody(byte[] body)
    {
        if (body is null || body.Length < 2)
            return null;

        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(0, 2));
        byte[] payload = body.Length > 2 ? body.AsSpan(2).ToArray() : Array.Empty<byte>();

        return new IpcMessage((IpcMessageType)type, payload);
    }
}
