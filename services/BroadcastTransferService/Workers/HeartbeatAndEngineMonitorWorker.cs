using System.Diagnostics;
using BroadcastTransferService.Models;
using BroadcastTransferService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Workers;

/// <summary>
/// Sends 202 service heartbeats AND polls registered ENGINE nodes (206 Master, future 207 Backup)
/// so the Web Portal & Orchestrator DB have 24/7 live status even when no MCR Controller UI is open.
/// </summary>
public sealed class HeartbeatAndEngineMonitorWorker : BackgroundService
{
    private readonly LiveConfigStore _cfg;
    private readonly OrchestratorClient _orchestrator;
    private readonly EngineRpcClient _engineRpc;
    private readonly FileTransferExecutor _executor;
    private readonly StartupSelfCheckService _selfCheck;
    private readonly ILogger<HeartbeatAndEngineMonitorWorker> _logger;
    private DateTime _lastSelfCheckUtc = DateTime.MinValue;
    private TransferServiceOptions Opt => _cfg.Current;

    public HeartbeatAndEngineMonitorWorker(
        LiveConfigStore cfg,
        OrchestratorClient orchestrator,
        EngineRpcClient engineRpc,
        FileTransferExecutor executor,
        StartupSelfCheckService selfCheck,
        ILogger<HeartbeatAndEngineMonitorWorker> logger)
    {
        _cfg = cfg;
        _orchestrator = orchestrator;
        _engineRpc = engineRpc;
        _executor = executor;
        _selfCheck = selfCheck;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int intervalSec = Math.Clamp(Opt.HeartbeatIntervalSeconds, 5, 60);
        _logger.LogInformation("HeartbeatAndEngineMonitorWorker started (interval={Sec}s)", intervalSec);

        // Run comprehensive startup self-check immediately when service boots!
        try
        {
            await _selfCheck.RunAllChecksAsync(stoppingToken);
            _lastSelfCheckUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Initial startup self-check failed: {Msg}", ex.Message);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Re-run self-check every 5 min (or every 60s while any check is failing)
                var checks = _selfCheck.LastResults;
                bool anyFailed = checks.Any(c => !c.Ok);
                int recheckSeconds = anyFailed ? 60 : 300;
                if ((DateTime.UtcNow - _lastSelfCheckUtc).TotalSeconds >= recheckSeconds)
                {
                    checks = await _selfCheck.RunAllChecksAsync(stoppingToken);
                    anyFailed = checks.Any(c => !c.Ok);
                    _lastSelfCheckUtc = DateTime.UtcNow;
                }

                // 1. Report 202 Transfer Service heartbeat
                using var proc = Process.GetCurrentProcess();
                double ramMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);

                var selfTelemetry = new Dictionary<string, object?>
                {
                    ["machine_name"] = Environment.MachineName,
                    ["service_account"] = $"{Environment.UserDomainName}\\{Environment.UserName}",
                    ["process_ram_mb"] = ramMb,
                    ["active_transfers"] = _executor.ActiveTransfers,
                    ["max_concurrent"] = Opt.MaxConcurrentTransfers,
                    ["max_bandwidth_mbps"] = Opt.MaxBandwidthMBps,
                    ["service_version"] = "1.3.0",
                    ["startup_checks"] = checks.Select(c => new
                    {
                        name = c.Name,
                        ok = c.Ok,
                        detail = c.Detail
                    }).ToList()
                };

                await _orchestrator.SendHeartbeatAsync(
                    Opt.NodeId,
                    Opt.DisplayName,
                    "TRANSFER_SERVICE",
                    "WORKER",
                    Opt.ChannelCode,
                    Opt.LocalIp,
                    0,
                    anyFailed ? "DEGRADED" : "ONLINE",
                    selfTelemetry,
                    stoppingToken);

                // 2. Poll all active ENGINE nodes (206 Master, future 207 Backup) & relay live telemetry
                var engines = await _orchestrator.GetEngineDevicesAsync(stoppingToken);
                foreach (var eng in engines)
                {
                    if (string.IsNullOrWhiteSpace(eng.IpAddress) || eng.ControlPort <= 0) continue;

                    var snap = await _engineRpc.GetStatusAsync(eng.IpAddress, eng.ControlPort, stoppingToken);
                    if (!snap.Reachable) continue; // Orchestrator watchdog will mark OFFLINE after 25s

                    bool lowDisk = snap.ClipsDiskTotalBytes > 0 && snap.ClipsDiskFreeGb < Opt.MinTargetFreeSpaceGb;
                    string engStatus = lowDisk ? "DEGRADED" : "ONLINE";

                    var engTelemetry = new Dictionary<string, object?>
                    {
                        ["transport_state"] = snap.TransportState,
                        ["active_item_title"] = snap.ActiveItemTitle,
                        ["clip_remaining_tc"] = snap.ClipRemainingTc,
                        ["program_tc"] = snap.ProgramTc,
                        ["output_dropped_frames"] = snap.OutputDroppedFrames,
                        ["underrun_frames"] = snap.UnderrunFrames,
                        ["genlock_locked"] = snap.GenlockLocked,
                        ["process_ram_mb"] = Math.Round(snap.ProcessRamMb, 1),
                        ["process_cpu_percent"] = Math.Round(snap.ProcessCpuPercent, 1),
                        ["clips_directory"] = snap.ClipsDirectory,
                        ["clips_disk_free_gb"] = Math.Round(snap.ClipsDiskFreeGb, 2),
                        ["clips_disk_total_gb"] = snap.ClipsDiskTotalBytes > 0
                            ? Math.Round(snap.ClipsDiskTotalBytes / (1024.0 * 1024.0 * 1024.0), 1)
                            : 0.0,
                        ["monitored_by"] = Opt.NodeId
                    };

                    await _orchestrator.SendHeartbeatAsync(
                        eng.DeviceId,
                        eng.DisplayName,
                        "ENGINE",
                        eng.Role,
                        eng.ChannelCode,
                        eng.IpAddress,
                        eng.ControlPort,
                        engStatus,
                        engTelemetry,
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Heartbeat/monitor tick failed: {Msg}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(intervalSec), stoppingToken);
        }
    }
}
