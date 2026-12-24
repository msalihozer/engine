using System.Diagnostics;
using BroadcastTransferService.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Services;

/// <summary>
/// Crash-safe, ON-AIR-aware atomic media copier & verifier:
///   1. Pre-flight check on target Engine (ON-AIR/CUED lock + D: >= 50 GB free space)
///   2. 3-tier source resolution (MAM HighRes -> Archive 192.168.3.254 -> Backup)
///   3. Skip-if-identical check (size + sample SHA-256 + engine probe)
///   4. Atomic .transfer.part copy with bandwidth throttle + 4s lease heartbeats
///   5. Sample SHA-256 verification -> atomic rename -> 206 FFmpeg clips.probe_file
///   6. Automatic cleanup of orphan .transfer.part on any error or shutdown
/// </summary>
public sealed class FileTransferExecutor
{
    private readonly LiveConfigStore _cfg;
    private readonly OrchestratorClient _orchestrator;
    private readonly EngineRpcClient _engineRpc;
    private readonly SourcePathResolver _resolver;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<FileTransferExecutor> _logger;

    private int _activeTransfers;
    private int _activeBroadcastTransfers; // HD & WAY live playout priority transfers
    public int ActiveTransfers => Volatile.Read(ref _activeTransfers);
    private TransferServiceOptions Opt => _cfg.Current;

    public FileTransferExecutor(
        LiveConfigStore cfg,
        OrchestratorClient orchestrator,
        EngineRpcClient engineRpc,
        SourcePathResolver resolver,
        SmbShareAuthenticator smbAuth,
        FileAuditLogger auditLog,
        ILogger<FileTransferExecutor> logger)
    {
        _cfg = cfg;
        _orchestrator = orchestrator;
        _engineRpc = engineRpc;
        _resolver = resolver;
        _smbAuth = smbAuth;
        _auditLog = auditLog;
        _logger = logger;
    }

    public async Task ExecuteJobAsync(TransferJobDto job, CancellationToken ct)
    {
        bool isRejiJob = string.Equals(job.ChannelCode, "Semerkand_REJI", StringComparison.OrdinalIgnoreCase);
        bool isBroadcastPriority = !isRejiJob; // Semerkand_HD & Semerkand_WAY have broadcast playout priority
        Interlocked.Increment(ref _activeTransfers);
        if (isBroadcastPriority) Interlocked.Increment(ref _activeBroadcastTransfers);
        string? activePartPath = null;

        // Shared live progress state so a dedicated 10s lease-keeper task keeps the lease alive
        // even during slow SMB seeks, hashing of 15 GB files, or 206 FFmpeg probes!
        string liveStage = "COPYING";
        string? liveSrcPath = null;
        string? liveDestPath = null;
        long liveBytesCopied = 0;
        long liveTotalBytes = job.ExpectedSizeBytes;
        double liveSpeedMbps = 0.0;
        int leaseAbortedFlag = 0;

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var leaseKeeper = Task.Run(async () =>
        {
            while (!jobCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), jobCts.Token);
                    var (_, lost) = await _orchestrator.ReportProgressAsync(
                        job.Id,
                        Volatile.Read(ref liveStage),
                        Volatile.Read(ref liveSrcPath),
                        Volatile.Read(ref liveDestPath),
                        Interlocked.Read(ref liveBytesCopied),
                        Interlocked.Read(ref liveTotalBytes),
                        liveSpeedMbps,
                        jobCts.Token);
                    if (lost)
                    {
                        Interlocked.Exchange(ref leaseAbortedFlag, 1);
                        jobCts.Cancel();
                        break;
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        });

        try
        {
            var jct = jobCts.Token;
            _logger.LogInformation(
                "Job #{JobId} started: {File} -> {Target} ({TargetIp}:{Port}) [prio={Prio}, attempt={Att}/{Max}]",
                job.Id, job.TargetFileName, job.TargetDeviceId, job.TargetIp, job.TargetControlPort,
                job.PriorityAirTime, job.AttemptCount, job.MaxAttempts);
            _auditLog.Info("Transfer",
                $"START job=#{job.Id} file={job.TargetFileName} target={job.TargetDeviceId} prio={job.PriorityAirTime} attempt={job.AttemptCount}/{job.MaxAttempts}");

            // 1. Resolve destination directory & path
            var (destOk, destDir, destPath, destErr) = ResolveDestinationPath(job);
            if (!destOk)
            {
                await FailWithLogAsync(job, $"Destination share unreachable: {destErr}", ct: ct);
                return;
            }

            // 2. Pre-flight check on Target Engine (ON-AIR lock + disk space + existing clip state)
            EngineProbeResult? preProbe = null;
            if (!string.IsNullOrWhiteSpace(job.TargetIp) && job.TargetControlPort > 0)
            {
                preProbe = await _engineRpc.ProbeFileAsync(
                    job.TargetIp, job.TargetControlPort, job.TargetFileName, probe: true, rescanLibrary: false, ct);

                if (preProbe.RpcReachable && preProbe.MethodSupported)
                {
                    if (!preProbe.SafeToOverwrite || preProbe.InUseOnAir || preProbe.InUseCued)
                    {
                        string msg = $"Target file '{job.TargetFileName}' is currently {(preProbe.InUseOnAir ? "ON-AIR" : "CUED")} on {job.TargetDeviceId} — deferred 60s.";
                        _logger.LogWarning("Job #{JobId}: {Msg}", job.Id, msg);
                        _auditLog.Warn("OnAirGuard", $"DEFER job=#{job.Id} {msg}");
                        await _orchestrator.FailJobAsync(job.Id, msg, deferredOnAir: true, retryAfterSeconds: 60, ct: ct);
                        return;
                    }

                    if (preProbe.ClipsDiskTotalBytes > 0 && preProbe.ClipsDiskFreeGb < Opt.MinTargetFreeSpaceGb)
                    {
                        string msg = $"CRITICAL: Target {job.TargetDeviceId} disk free space is {preProbe.ClipsDiskFreeGb:F1} GB (< {Opt.MinTargetFreeSpaceGb:F0} GB safety threshold).";
                        _logger.LogError("Job #{JobId}: {Msg}", job.Id, msg);
                        _auditLog.Error("DiskGuard", msg);
                        await _orchestrator.PostAuditAsync("CRITICAL", "ENGINE", "DISK_SPACE_LOW", msg, job.TargetDeviceId, job.Id, ct: ct);
                        await _orchestrator.FailJobAsync(job.Id, msg, retryAfterSeconds: 120, ct: ct);
                        return;
                    }
                }
                else if (preProbe.RpcReachable && !preProbe.MethodSupported)
                {
                    // Legacy engine (v1.4.0 before Step 2 upgrade): still guard ON-AIR via playlist.get!
                    bool active = await _engineRpc.IsFileInActivePlaylistOnLegacyEngineAsync(
                        job.TargetIp, job.TargetControlPort, job.TargetFileName, ct);
                    if (active)
                    {
                        string msg = $"Target file '{job.TargetFileName}' is ON-AIR/CUED on legacy engine {job.TargetDeviceId} — deferred 60s.";
                        _auditLog.Warn("OnAirGuard", $"DEFER job=#{job.Id} {msg}");
                        await _orchestrator.FailJobAsync(job.Id, msg, deferredOnAir: true, retryAfterSeconds: 60, ct: ct);
                        return;
                    }
                }
            }

            // 3. 3-Tier Source Resolution (MAM HighRes -> Archive 192.168.3.254 -> Backup)
            var src = await _resolver.ResolveAsync(job, ct);
            if (!src.Found)
            {
                string checkedList = src.CheckedCandidates.Count > 0
                    ? string.Join(" | ", src.CheckedCandidates)
                    : "(no candidate paths returned from MAM or manifest)";
                string msg = $"Source file not found in any tier for '{job.LplFileId}' (mamFileId={job.MamFileId}). Checked: {checkedList}";
                await FailWithLogAsync(job, msg, ct: ct);
                return;
            }

            _logger.LogInformation(
                "Job #{JobId}: Resolved source via {Tier}: {Path} ({SizeMb:F1} MB)",
                job.Id, src.TierUsed, src.ResolvedPath, src.FileSizeBytes / (1024.0 * 1024.0));

            // 4. Compute source sample SHA-256 & check if destination already has exact valid copy!
            Volatile.Write(ref liveSrcPath, src.ResolvedPath);
            Volatile.Write(ref liveDestPath, destPath);
            Interlocked.Exchange(ref liveTotalBytes, src.FileSizeBytes);
            await _orchestrator.ReportProgressAsync(
                job.Id, "COPYING", src.ResolvedPath, destPath, 0, src.FileSizeBytes, 0.0, jct);

            var (srcHash, srcLen) = await SampleHasher.ComputeAsync(src.ResolvedPath, jct);

            if (File.Exists(destPath))
            {
                try
                {
                    var destInfo = new FileInfo(destPath);
                    if (destInfo.Length == srcLen)
                    {
                        var (destHash, _) = await SampleHasher.ComputeAsync(destPath, ct);
                        bool engineValid = preProbe == null || !preProbe.RpcReachable || !preProbe.MethodSupported || preProbe.Valid;
                        if (string.Equals(srcHash, destHash, StringComparison.OrdinalIgnoreCase) && engineValid)
                        {
                            // Trigger rescan so 206 playlist flips READY immediately
                            bool probeOk = false;
                            if (preProbe is { RpcReachable: true, MethodSupported: true })
                            {
                                var verify = await _engineRpc.ProbeFileAsync(
                                    job.TargetIp, job.TargetControlPort, job.TargetFileName, probe: true, rescanLibrary: true, ct);
                                probeOk = verify.Valid;
                            }
                            await _orchestrator.CompleteJobAsync(
                                job.Id, "ALREADY_EXISTS", src.ResolvedPath, destPath, srcLen,
                                srcHash, destHash, probeOk, $"Verified existing identical clip ({src.TierUsed})", ct);
                            _auditLog.Info("Transfer", $"ALREADY_EXISTS job=#{job.Id} file={job.TargetFileName} bytes={srcLen} probeOk={probeOk}");
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Job #{JobId}: Existing destination check failed; will re-copy.", job.Id);
                }
            }

            // 5. Atomic .transfer.part copy with bandwidth throttling + lease heartbeat every 4s
            string partPath = destPath + ".transfer.part";
            activePartPath = partPath;
            TryDeleteFile(partPath);

            await _orchestrator.ReportProgressAsync(
                job.Id, "COPYING", src.ResolvedPath, destPath, 0, srcLen, 0.0, ct);

            // 1) Adaptive chunk size based on file size (larger files transfer with larger sequential blocks)
            int chunkBytes = srcLen >= 5L * 1024 * 1024 * 1024 ? 16 * 1024 * 1024
                           : srcLen >= 1L * 1024 * 1024 * 1024 ? 8 * 1024 * 1024
                           : srcLen >= 100L * 1024 * 1024      ? 4 * 1024 * 1024
                           : 2 * 1024 * 1024;
            byte[] buffer = new byte[chunkBytes];
            long bytesCopied = 0;
            var swTotal = Stopwatch.StartNew();
            var swReport = Stopwatch.StartNew();
            var swPace = Stopwatch.StartNew();
            long bytesSinceReport = 0;

            // 2) Network-aware adaptive AIMD bandwidth controller:
            //    - No artificial ceiling when network/disk is healthy (all channels can reach 100+ MB/s!)
            //    - Priority: HD & WAY (broadcast) > REJI (guaranteed >= 45 MB/s floor even under contention)
            //    - Large files (>1 GB) ramp up faster and hold higher floor
            double bigFileBonusMBps = srcLen >= 1L * 1024 * 1024 * 1024 ? 15.0 : 0.0;
            double minFloorMBps = isRejiJob ? 45.0 : (65.0 + bigFileBonusMBps);
            double adaptiveTargetMBps = 120.0 + bigFileBonusMBps;
            double emaSpeedMBps = 0.0;

            await using (var srcStream = new FileStream(
                src.ResolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: chunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var dstStream = new FileStream(
                partPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: chunkBytes, FileOptions.Asynchronous))
            {
                int read;
                while ((read = await srcStream.ReadAsync(buffer.AsMemory(0, chunkBytes), ct)) > 0)
                {
                    swPace.Restart();
                    await dstStream.WriteAsync(buffer.AsMemory(0, read), jct);
                    double writeSec = Math.Max(0.001, swPace.Elapsed.TotalSeconds);
                    bytesCopied += read;
                    bytesSinceReport += read;
                    Interlocked.Exchange(ref liveBytesCopied, bytesCopied);

                    double instantMBps = (read / (1024.0 * 1024.0)) / writeSec;
                    emaSpeedMBps = emaSpeedMBps <= 0.1 ? instantMBps : (emaSpeedMBps * 0.75 + instantMBps * 0.25);

                    int activeNow = Math.Max(1, ActiveTransfers);
                    int activeBroadcast = Volatile.Read(ref _activeBroadcastTransfers);
                    bool congested = writeSec > (chunkBytes / (40.0 * 1024.0 * 1024.0)) && activeNow > 1;

                    if (Opt.MaxBandwidthMBps > 0)
                    {
                        // Optional manual ceiling if operator explicitly sets MaxBandwidthMBps > 0
                        double capMBps = activeNow == 1
                            ? Opt.MaxBandwidthMBps
                            : Math.Max(minFloorMBps, Opt.MaxBandwidthMBps / activeNow);
                        double targetSec = read / (capMBps * 1024.0 * 1024.0);
                        if (targetSec > writeSec + 0.005)
                        {
                            int sleepMs = (int)Math.Min(1000, (targetSec - writeSec) * 1000.0);
                            if (sleepMs > 0) await Task.Delay(sleepMs, jct);
                        }
                    }
                    else
                    {
                        // Automatic network-aware mode (MaxBandwidthMBps == 0):
                        // - If only 1 transfer or network is uncongested -> run full speed (no artificial throttle!)
                        // - If multiple transfers compete AND network/disk shows latency:
                        //     * HD/WAY (broadcast priority) keeps top speed (gentle backoff x0.92, fast recovery +12 MB/s)
                        //     * REJI yields gently to HD/WAY while guaranteeing >= 45 MB/s floor
                        if (activeNow > 1 && isRejiJob && activeBroadcast > 0 && congested)
                        {
                            adaptiveTargetMBps = Math.Max(minFloorMBps, Math.Min(adaptiveTargetMBps * 0.85, emaSpeedMBps * 0.90));
                            double targetSec = read / (adaptiveTargetMBps * 1024.0 * 1024.0);
                            if (targetSec > writeSec + 0.005)
                            {
                                int sleepMs = (int)Math.Min(400, (targetSec - writeSec) * 1000.0);
                                if (sleepMs > 0) await Task.Delay(sleepMs, jct);
                            }
                        }
                        else
                        {
                            // Uncongested or broadcast-priority transfer: ramp smoothly back to full network speed
                            double step = isBroadcastPriority ? 14.0 : 8.0;
                            adaptiveTargetMBps = Math.Min(1000.0, Math.Max(adaptiveTargetMBps + step, emaSpeedMBps * 1.15));
                        }
                    }

                    // Renew lease & broadcast live progress every 3 seconds
                    if (swReport.ElapsedMilliseconds >= 3000)
                    {
                        double speedMbps = (bytesSinceReport / (1024.0 * 1024.0)) / Math.Max(0.1, swReport.Elapsed.TotalSeconds);
                        liveSpeedMbps = speedMbps;
                        var (_, leaseLost) = await _orchestrator.ReportProgressAsync(
                            job.Id, "COPYING", src.ResolvedPath, destPath, bytesCopied, srcLen, speedMbps, jct);
                        if (leaseLost)
                        {
                            throw new InvalidOperationException("Orchestrator rejected progress update (lease lost or job cancelled).");
                        }
                        swReport.Restart();
                        bytesSinceReport = 0;
                    }
                }
                await dstStream.FlushAsync(jct);
            }

            // 6. Verify .transfer.part exact size & sample SHA-256
            Volatile.Write(ref liveStage, "VERIFYING");
            liveSpeedMbps = 0.0;
            await _orchestrator.ReportProgressAsync(
                job.Id, "VERIFYING", src.ResolvedPath, destPath, bytesCopied, srcLen, 0.0, jct);

            var (partHash, partLen) = await SampleHasher.ComputeAsync(partPath, ct);
            if (partLen != srcLen || !string.Equals(srcHash, partHash, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                activePartPath = null;
                await FailWithLogAsync(
                    job,
                    $"Integrity verification failed! srcLen={srcLen} partLen={partLen} srcHash={srcHash[..12]} partHash={partHash[..12]}",
                    ct: ct);
                return;
            }

            // Re-verify ON-AIR lock immediately before replacing an existing file
            if (File.Exists(destPath) && !string.IsNullOrWhiteSpace(job.TargetIp) && job.TargetControlPort > 0)
            {
                var recheck = await _engineRpc.ProbeFileAsync(
                    job.TargetIp, job.TargetControlPort, job.TargetFileName, probe: false, rescanLibrary: false, ct);
                if (recheck.RpcReachable && recheck.MethodSupported && (!recheck.SafeToOverwrite || recheck.InUseOnAir || recheck.InUseCued))
                {
                    TryDeleteFile(partPath);
                    activePartPath = null;
                    string msg = $"Target '{job.TargetFileName}' went ON-AIR/CUED during copy — deferred 60s without overwriting.";
                    _auditLog.Warn("OnAirGuard", $"DEFER job=#{job.Id} {msg}");
                    await _orchestrator.FailJobAsync(job.Id, msg, deferredOnAir: true, retryAfterSeconds: 60, ct: ct);
                    return;
                }
            }

            // 7. Atomic rename (.transfer.part -> final .mxf)
            File.Move(partPath, destPath, overwrite: true);
            activePartPath = null;

            // 8. Target Engine FFmpeg probe + playlist auto-refresh
            bool engineProbeOk = false;
            string note = $"Copied via {src.TierUsed} in {swTotal.Elapsed.TotalSeconds:F1}s";

            if (!string.IsNullOrWhiteSpace(job.TargetIp) && job.TargetControlPort > 0)
            {
                var postProbe = await _engineRpc.ProbeFileAsync(
                    job.TargetIp, job.TargetControlPort, job.TargetFileName, probe: true, rescanLibrary: true, ct);

                if (postProbe.RpcReachable && postProbe.MethodSupported)
                {
                    if (!postProbe.Valid)
                    {
                        string msg = $"206 FFmpeg probe REJECTED copied file '{job.TargetFileName}': {postProbe.Error}";
                        TryDeleteFile(destPath);
                        await FailWithLogAsync(job, msg, ct: ct);
                        return;
                    }
                    engineProbeOk = true;
                    note += $" | 206 FFmpeg probe OK ({postProbe.DurationFrames} frames, compliant={postProbe.BroadcastCompliant})";
                }
                else if (postProbe.RpcReachable && !postProbe.MethodSupported)
                {
                    note += " | Engine v1.4 (clips.probe_file not yet installed); verified by size+SHA256";
                }
                else
                {
                    note += $" | Engine RPC unreachable for post-probe ({postProbe.Error}); verified by size+SHA256";
                }
            }

            await _orchestrator.CompleteJobAsync(
                job.Id, "COMPLETED", src.ResolvedPath, destPath, srcLen,
                srcHash, partHash, engineProbeOk, note, ct);

            double avgMbps = (srcLen / (1024.0 * 1024.0)) / Math.Max(0.1, swTotal.Elapsed.TotalSeconds);
            _logger.LogInformation(
                "Job #{JobId} COMPLETED: {File} ({SizeMb:F1} MB @ {Speed:F1} MB/s, probeOk={Probe})",
                job.Id, job.TargetFileName, srcLen / (1024.0 * 1024.0), avgMbps, engineProbeOk);
            _auditLog.Info("Transfer",
                $"DONE job=#{job.Id} file={job.TargetFileName} size={srcLen} avg={avgMbps:F1}MB/s tier={src.TierUsed} probeOk={engineProbeOk}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (activePartPath != null) TryDeleteFile(activePartPath);
            _auditLog.Warn("Transfer", $"CANCELLED_ON_SHUTDOWN job=#{job.Id} file={job.TargetFileName} (cleaned .transfer.part)");
            throw;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref leaseAbortedFlag) == 1)
        {
            if (activePartPath != null) TryDeleteFile(activePartPath);
            _auditLog.Warn("Transfer", $"ABORTED_CANCELLED job=#{job.Id} file={job.TargetFileName} (job cancelled/reclaimed on Orchestrator)");
        }
        catch (Exception ex)
        {
            if (activePartPath != null) TryDeleteFile(activePartPath);
            await FailWithLogAsync(job, $"Transfer exception: {ex.Message}", ct: CancellationToken.None);
        }
        finally
        {
            jobCts.Cancel();
            try { await leaseKeeper; } catch { }
            if (isBroadcastPriority) Interlocked.Decrement(ref _activeBroadcastTransfers);
            Interlocked.Decrement(ref _activeTransfers);
        }
    }

    private (bool Ok, string DestDir, string DestPath, string Error) ResolveDestinationPath(TransferJobDto job)
    {
        var candidates = new List<string>();

        if (Opt.TargetShareOverrides.TryGetValue(job.TargetDeviceId, out string? ov) && !string.IsNullOrWhiteSpace(ov))
            candidates.Add(ov.Trim().TrimEnd('\\'));

        if (!string.IsNullOrWhiteSpace(job.TargetClipsUnc))
            candidates.Add(job.TargetClipsUnc.Trim().TrimEnd('\\'));

        if (!string.IsNullOrWhiteSpace(job.DestPath))
        {
            string? dir = Path.GetDirectoryName(job.DestPath);
            if (!string.IsNullOrWhiteSpace(dir)) candidates.Add(dir.TrimEnd('\\'));
        }

        // Automatic fallback between \\<ip>\Clips and \\<ip>\ClipsSemTV if share name differs
        if (!string.IsNullOrWhiteSpace(job.TargetIp))
        {
            candidates.Add($@"\\{job.TargetIp}\Clips");
            candidates.Add($@"\\{job.TargetIp}\ClipsSemTV");
        }

        var uniqueDirs = candidates
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string dir in uniqueDirs)
        {
            try
            {
                if (dir.StartsWith(@"\\")) _smbAuth.EnsureConnected(dir);
                if (Directory.Exists(dir))
                {
                    return (true, dir, Path.Combine(dir, job.TargetFileName), "");
                }
            }
            catch { }
        }

        return (false, "", "", $"None of the target clip directories are reachable: {string.Join(", ", uniqueDirs)}");
    }

    private async Task FailWithLogAsync(TransferJobDto job, string message, CancellationToken ct)
    {
        _logger.LogError("Job #{JobId} FAILED: {Msg}", job.Id, message);
        _auditLog.Error("Transfer", $"FAIL job=#{job.Id} file={job.TargetFileName} err={message}");
        try
        {
            await _orchestrator.FailJobAsync(job.Id, message, ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not report failure of job #{JobId} to Orchestrator", job.Id);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
