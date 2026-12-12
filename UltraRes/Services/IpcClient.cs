using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using UltraRes.Models;

namespace UltraRes.Services;

public class IpcClient : IDisposable
{
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private Task? _readLoop;

    public event Action<IpcMessage>? MessageReceived;
    public event Action? Disconnected;

    public static string GeneratePipeName(int processId) => $"UltraRes_Overlay_{processId}";

    public async Task ConnectAsync(string pipeName, CancellationToken ct)
    {
        _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await _pipe.ConnectAsync(ct).ConfigureAwait(false);

        _readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _readLoop = Task.Run(() => ReadLoopAsync(_readCts.Token), _readCts.Token);
    }

    public async Task SendAsync(IpcMessage message, CancellationToken ct)
    {
        if (_pipe is null || !_pipe.IsConnected)
            throw new InvalidOperationException("Pipe is not connected.");

        byte[] data = IpcProtocol.Serialize(message);
        await _pipe.WriteAsync(data, 0, data.Length, ct).ConfigureAwait(false);
        await _pipe.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _pipe is not null && _pipe.IsConnected)
            {
                // Read 4-byte length prefix
                byte[] lenBuf = new byte[4];
                if (!await ReadExactAsync(lenBuf, ct).ConfigureAwait(false))
                    break;

                uint bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                if (bodyLen < 2)
                    break;

                // Read body bytes
                byte[] body = new byte[bodyLen];
                if (!await ReadExactAsync(body, ct).ConfigureAwait(false))
                    break;

                IpcMessage? msg = IpcProtocol.DeserializeBody(body);
                if (msg is not null)
                    MessageReceived?.Invoke(msg);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }

        Disconnected?.Invoke();
    }

    /// <summary>
    /// Reads exactly buffer.Length bytes from the pipe. Returns false on EOF or broken pipe.
    /// </summary>
    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await _pipe!.ReadAsync(buffer, offset, buffer.Length - offset, ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        _readCts?.Cancel();
        try { _readLoop?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _pipe?.Dispose();
        _readCts?.Dispose();
        _pipe = null;
        _readCts = null;
        _readLoop = null;
    }
}
