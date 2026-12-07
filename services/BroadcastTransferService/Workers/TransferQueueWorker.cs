using BroadcastTransferService.Models;
using BroadcastTransferService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Workers;

public sealed class TransferQueueWorker : BackgroundService
{
    private readonly TransferServiceOptions _opt;
    private readonly OrchestratorClient _orchestrator;
    private readonly FileTransferExecutor _executor;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<TransferQueueWorker> _logger;

    public TransferQueueWorker(
        IOptions<TransferServiceOptions> options,
        OrchestratorClient orchestrator,
        FileTransferExecutor executor,
        FileAuditLogger auditLog,
        ILogger<TransferQueueWorker> logger)
    {
        _opt = options.Value;
        _orchestrator = orchestrator;
        _executor = executor;
        _auditLog = auditLog;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int workers = Math.Clamp(_opt.MaxConcurrentTransfers, 1, 4);
        _logger.LogInformation(
            "TransferQueueWorker starting {Count} parallel transfer slot(s) (maxBandwidth={Bw} MB/s, minFree={MinGb} GB)",
            workers, _opt.MaxBandwidthMBps, _opt.MinTargetFreeSpaceGb);
        _auditLog.Info("QueueWorker", $"Started with {workers} parallel slot(s), cap={_opt.MaxBandwidthMBps} MB/s");

        var tasks = new List<Task>(workers);
        for (int i = 1; i <= workers; i++)
        {
            int slotId = i;
            tasks.Add(RunSlotLoopAsync(slotId, stoppingToken));
        }

        await Task.WhenAll(tasks);
    }

    private async Task RunSlotLoopAsync(int slotId, CancellationToken ct)
    {
        int pollMs = Math.Clamp(_opt.PollIntervalMs, 500, 15000);
        // Stagger startup slightly so slots don't hammer the API at the exact same millisecond
        await Task.Delay(slotId * 300, ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var jobs = await _orchestrator.ClaimJobsAsync(maxJobs: 1, ct);
                if (jobs.Count == 0)
                {
                    await Task.Delay(pollMs, ct);
                    continue;
                }

                foreach (var job in jobs)
                {
                    await _executor.ExecuteJobAsync(job, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Worker slot #{Slot}: Orchestrator poll error: {Err}", slotId, ex.Message);
                await Task.Delay(Math.Min(10000, pollMs * 2), ct);
            }
        }
    }
}
