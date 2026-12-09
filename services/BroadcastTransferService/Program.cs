using BroadcastTransferService.Models;
using BroadcastTransferService.Services;
using BroadcastTransferService.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "BroadcastTransferService";
});

builder.Services.Configure<TransferServiceOptions>(
    builder.Configuration.GetSection(TransferServiceOptions.SectionName));

builder.Services.AddSingleton<LiveConfigStore>();
builder.Services.AddSingleton<FileAuditLogger>();
builder.Services.AddSingleton<SmbShareAuthenticator>();
builder.Services.AddSingleton<OrchestratorClient>();
builder.Services.AddSingleton<EngineRpcClient>();
builder.Services.AddSingleton<SourcePathResolver>();
builder.Services.AddSingleton<FileTransferExecutor>();
builder.Services.AddSingleton<StartupSelfCheckService>();
builder.Services.AddSingleton<SemOtomasyonLogWriter>();

builder.Services.AddHostedService<ConfigWebUiWorker>();
builder.Services.AddHostedService<OrchestratorProxyWorker>();
builder.Services.AddHostedService<HeartbeatAndEngineMonitorWorker>();
builder.Services.AddHostedService<TransferQueueWorker>();
builder.Services.AddHostedService<ManifestWatcherWorker>();
builder.Services.AddHostedService<BroadcastAuditCollectorWorker>();

var host = builder.Build();
host.Run();
