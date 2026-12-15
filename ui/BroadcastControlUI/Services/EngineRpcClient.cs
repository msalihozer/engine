using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BroadcastControlUI.Services;

public sealed class RpcResponse
{
    public long Id { get; set; }
    public bool Ok { get; set; }
    public JsonElement Result { get; set; }
    public string Error { get; set; } = "";
}

/// <summary>
/// Thread-safe persistent TCP length-prefixed JSON-RPC client for BroadcastEngineService.
/// </summary>
public sealed class EngineRpcClient : IDisposable
{
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private TcpClient? _client;
    private NetworkStream? _stream;
    private long _nextId = 1;

    public string Host { get; private set; } = "127.0.0.1";
    public int Port { get; private set; } = 9550;
    public bool IsConnected => _client?.Connected == true && _stream != null;

    public async Task<bool> ConnectAsync(string host, int port, int timeoutMs = 1500, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            DisconnectInternal();
            Host = host;
            Port = port;
            var tcp = new TcpClient { NoDelay = true };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 10000)));
            await tcp.ConnectAsync(host, port, cts.Token);
            _client = tcp;
            _stream = tcp.GetStream();
            return true;
        }
        catch
        {
            DisconnectInternal();
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void Disconnect()
    {
        _ioLock.Wait();
        try { DisconnectInternal(); }
        finally { _ioLock.Release(); }
    }

    private void DisconnectInternal()
    {
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        _stream = null;
        _client = null;
    }

    public async Task<RpcResponse> CallAsync(string method, object? parameters = null, CancellationToken ct = default, int timeoutMs = 4000)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (_stream == null || _client == null || !_client.Connected)
            {
                return new RpcResponse { Ok = false, Error = "Not connected to BroadcastEngineService" };
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, 120000)));
            var callCt = cts.Token;

            long id = Interlocked.Increment(ref _nextId);
            var reqObj = new { id, method, @params = parameters ?? new { } };
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(reqObj);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)payload.Length);

            await _stream.WriteAsync(header, callCt);
            await _stream.WriteAsync(payload, callCt);
            await _stream.FlushAsync(callCt);

            byte[] respHdr = new byte[4];
            await ReadExactAsync(_stream, respHdr, callCt);
            uint respLen = BinaryPrimitives.ReadUInt32BigEndian(respHdr);
            if (respLen == 0 || respLen > 32 * 1024 * 1024)
            {
                DisconnectInternal();
                return new RpcResponse { Ok = false, Error = "Invalid response frame length" };
            }

            byte[] respBuf = new byte[respLen];
            await ReadExactAsync(_stream, respBuf, callCt);

            using var doc = JsonDocument.Parse(respBuf);
            var root = doc.RootElement;
            return new RpcResponse
            {
                Id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : id,
                Ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean(),
                Result = root.TryGetProperty("result", out var resEl) ? resEl.Clone() : default,
                Error = root.TryGetProperty("error", out var errEl) ? (errEl.GetString() ?? "") : ""
            };
        }
        catch (Exception ex)
        {
            DisconnectInternal();
            return new RpcResponse { Ok = false, Error = ex.Message };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n <= 0) throw new IOException("Connection closed by engine");
            offset += n;
        }
    }

    public void Dispose()
    {
        DisconnectInternal();
        _ioLock.Dispose();
    }
}
