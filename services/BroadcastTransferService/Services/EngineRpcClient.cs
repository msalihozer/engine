using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BroadcastTransferService.Models;

namespace BroadcastTransferService.Services;

/// <summary>
/// Speaks the 4-byte big-endian length-prefixed JSON-RPC protocol of BroadcastEngineService (port 9550).
/// </summary>
public sealed class EngineRpcClient
{
    private long _reqId;

    private async Task<JsonDocument> CallAsync(
        string host,
        int port,
        string method,
        object? parameters,
        int timeoutMs,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, cts.Token);
        await using var stream = tcp.GetStream();

        long id = Interlocked.Increment(ref _reqId);
        var payloadObj = new
        {
            id,
            method,
            @params = parameters ?? new { }
        };
        byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj));
        byte[] hdr = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(hdr, body.Length);

        await stream.WriteAsync(hdr, cts.Token);
        await stream.WriteAsync(body, cts.Token);
        await stream.FlushAsync(cts.Token);

        byte[] rhdr = new byte[4];
        await ReadExactAsync(stream, rhdr, cts.Token);
        int rlen = BinaryPrimitives.ReadInt32BigEndian(rhdr);
        if (rlen <= 0 || rlen > 8 * 1024 * 1024)
        {
            throw new IOException($"Invalid RPC response frame length: {rlen}");
        }

        byte[] rbody = new byte[rlen];
        await ReadExactAsync(stream, rbody, cts.Token);
        return JsonDocument.Parse(rbody);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buf, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(offset, buf.Length - offset), ct);
            if (n <= 0) throw new EndOfStreamException("Engine RPC connection closed prematurely");
            offset += n;
        }
    }

    public async Task<EngineStatusSnapshot> GetStatusAsync(string host, int port, CancellationToken ct)
    {
        var snap = new EngineStatusSnapshot();
        try
        {
            using var doc = await CallAsync(host, port, "system.get_status", new { }, 4000, ct);
            var root = doc.RootElement;
            if (!GetBool(root, "ok"))
            {
                snap.Error = GetString(root, "error");
                return snap;
            }
            var r = root.GetProperty("result");
            snap.Reachable = true;
            snap.NodeId = GetString(r, "node_id");
            snap.TransportState = GetString(r, "transport_state");
            snap.ActiveItemTitle = GetString(r, "active_item_title");
            snap.ClipRemainingTc = GetString(r, "clip_remaining_tc");
            snap.ProgramTc = GetString(r, "program_tc");
            snap.UnderrunFrames = GetLong(r, "underrun_frames");
            snap.ClipsDirectory = GetString(r, "clips_directory");

            if (r.TryGetProperty("hardware", out var hw))
            {
                snap.OutputDroppedFrames = GetLong(hw, "output_dropped_frames");
                snap.GenlockLocked = GetBool(hw, "genlock_locked");
            }
            if (r.TryGetProperty("system", out var sys))
            {
                snap.ProcessRamMb = GetDouble(sys, "process_ram_mb");
                snap.ProcessCpuPercent = GetDouble(sys, "process_cpu_percent");
                snap.ClipsDiskFreeGb = GetDouble(sys, "clips_disk_free_gb");
                snap.ClipsDiskTotalBytes = GetLong(sys, "clips_disk_total_bytes");
            }
        }
        catch (Exception ex)
        {
            snap.Reachable = false;
            snap.Error = ex.Message;
        }
        return snap;
    }

    public async Task<EngineProbeResult> ProbeFileAsync(
        string host,
        int port,
        string fileName,
        bool probe,
        bool rescanLibrary,
        CancellationToken ct)
    {
        var res = new EngineProbeResult();
        try
        {
            using var doc = await CallAsync(
                host,
                port,
                "clips.probe_file",
                new { file_name = fileName, probe, rescan_library = rescanLibrary },
                15000,
                ct);

            var root = doc.RootElement;
            res.RpcReachable = true;
            if (!GetBool(root, "ok"))
            {
                string err = GetString(root, "error");
                res.Error = err;
                if (err.Contains("Unknown method", StringComparison.OrdinalIgnoreCase))
                {
                    res.MethodSupported = false;
                }
                return res;
            }

            var r = root.GetProperty("result");
            res.MethodSupported = true;
            res.Exists = GetBool(r, "exists");
            res.FileSizeBytes = GetLong(r, "file_size_bytes");
            res.InUseOnAir = GetBool(r, "in_use_on_air");
            res.InUseCued = GetBool(r, "in_use_cued");
            res.SafeToOverwrite = GetBool(r, "safe_to_overwrite", true);
            res.Valid = GetBool(r, "valid");
            res.BroadcastCompliant = GetBool(r, "broadcast_compliant");
            res.DurationFrames = GetLong(r, "duration_frames");
            res.ClipsDiskFreeGb = GetDouble(r, "clips_disk_free_gb");
            res.ClipsDiskFreeBytes = GetLong(r, "clips_disk_free_bytes");
            res.ClipsDiskTotalBytes = GetLong(r, "clips_disk_total_bytes");
            res.Error = GetString(r, "error");
        }
        catch (Exception ex)
        {
            res.RpcReachable = false;
            res.Error = ex.Message;
        }
        return res;
    }

    public async Task<bool> IsFileInActivePlaylistOnLegacyEngineAsync(
        string host, int port, string fileName, CancellationToken ct)
    {
        try
        {
            using var doc = await CallAsync(host, port, "playlist.get", new { }, 4000, ct);
            var root = doc.RootElement;
            if (!GetBool(root, "ok")) return false;
            if (!root.GetProperty("result").TryGetProperty("items", out var items)) return false;

            foreach (var it in items.EnumerateArray())
            {
                string st = GetString(it, "state");
                if (st is not ("ON_AIR" or "CUED")) continue;
                string fp = GetString(it, "file_path");
                if (string.IsNullOrEmpty(fp)) continue;
                if (string.Equals(Path.GetFileName(fp), fileName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<JsonDocument?> CallRawAsync(string host, int port, string method, object? parameters, int timeoutMs, CancellationToken ct)
    {
        try
        {
            return await CallAsync(host, port, method, parameters, timeoutMs, ct);
        }
        catch
        {
            return null;
        }
    }

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool GetBool(JsonElement el, string name, bool fallback = false) =>
        el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : fallback;

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt64(out long l) ? l : 0;

    private static double GetDouble(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.TryGetDouble(out double d) ? d : 0.0;
}
