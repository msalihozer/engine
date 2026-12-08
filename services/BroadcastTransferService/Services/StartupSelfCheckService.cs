using BroadcastTransferService.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace BroadcastTransferService.Services;

public sealed record SelfCheckItem(
    string Name,
    bool Ok,
    string Detail,
    DateTime CheckedAtUtc);

/// <summary>
/// Runs comprehensive startup, periodic, and on-demand diagnostics on 192.168.3.202.
/// Reads live configuration from LiveConfigStore so Config Web UI edits test immediately!
/// </summary>
public sealed class StartupSelfCheckService
{
    private readonly LiveConfigStore _cfg;
    private readonly OrchestratorClient _orchestrator;
    private readonly EngineRpcClient _engineRpc;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<StartupSelfCheckService> _logger;

    private volatile IReadOnlyList<SelfCheckItem> _lastResults = Array.Empty<SelfCheckItem>();
    public IReadOnlyList<SelfCheckItem> LastResults => _lastResults;

    public StartupSelfCheckService(
        LiveConfigStore cfg,
        OrchestratorClient orchestrator,
        EngineRpcClient engineRpc,
        SmbShareAuthenticator smbAuth,
        FileAuditLogger auditLog,
        ILogger<StartupSelfCheckService> logger)
    {
        _cfg = cfg;
        _orchestrator = orchestrator;
        _engineRpc = engineRpc;
        _smbAuth = smbAuth;
        _auditLog = auditLog;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SelfCheckItem>> RunAllChecksAsync(CancellationToken ct, bool forceReauth = false)
    {
        var opt = _cfg.Current;
        var results = new List<SelfCheckItem>();
        DateTime now = DateTime.UtcNow;

        // 1. Service Identity & SMB Credential Check
        string identity = $"{Environment.UserDomainName}\\{Environment.UserName}";
        bool isSystem = Environment.UserName.EndsWith("$", StringComparison.OrdinalIgnoreCase) ||
                        Environment.UserName.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase);
        bool identityOk = !isSystem || _smbAuth.HasConfiguredCredentials;
        string identityDetail = isSystem
            ? (_smbAuth.HasConfiguredCredentials
                ? $"Running as {identity} (Workgroup + SMB auth: {opt.SmbCredentials.Username})"
                : $"Running as {identity} — SMB kimlik bilgisi girilmemiş!")
            : $"Running as {identity}";
        results.Add(new SelfCheckItem("service_identity", identityOk, identityDetail, now));

        // 2. Orchestrator API & Key Check
        bool orchOk = false;
        string orchDetail;
        List<DeviceDto> engines = new();
        try
        {
            engines = await _orchestrator.GetEngineDevicesAsync(ct);
            orchOk = true;
            orchDetail = $"Connected to {opt.OrchestratorUrl} ({engines.Count} active engine node)";
        }
        catch (Exception ex)
        {
            orchDetail = $"Orchestrator API error ({opt.OrchestratorUrl}): {ex.Message}";
        }
        results.Add(new SelfCheckItem("orchestrator_api", orchOk, orchDetail, now));

        // 3. Libero MAM SQL Check
        bool mamOk = false;
        string mamDetail;
        try
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = opt.MamSql.Server,
                InitialCatalog = opt.MamSql.Database,
                UserID = opt.MamSql.User,
                Password = opt.MamSql.Password,
                Encrypt = false,
                TrustServerCertificate = true,
                ConnectTimeout = 5
            };
            await using var conn = new SqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM dbo.Files WHERE ISNULL(deleted,0)=0";
            int cnt = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
            mamOk = true;
            mamDetail = $"Connected to {opt.MamSql.Server}/{opt.MamSql.Database} ({cnt:N0} clips)";
        }
        catch (Exception ex)
        {
            mamDetail = $"MAM SQL error ({opt.MamSql.Server}/{opt.MamSql.Database}): {ex.Message}";
        }
        results.Add(new SelfCheckItem("mam_sql", mamOk, mamDetail, now));

        // 4. Configurable SMB Share Checks (MAM HighRes, Yayın Arşivi 172.30.6.70, Yayın Listeleri 172.30.6.70)
        results.Add(CheckDirectory("smb_mam_highres", opt.MamHighResRoot, now, forceReauth));
        results.Add(CheckDirectory("smb_yayin_arsiv", opt.ArchiveRoot, now, forceReauth));
        results.Add(CheckDirectory("smb_playlists_70", opt.ManifestWatch.RootUnc, now, forceReauth));

        // 5. Target Engine(s) SMB + RPC Check
        if (engines.Count == 0)
        {
            results.Add(CheckTargetShare(opt, "playout-206-master", "192.168.3.206", @"\\192.168.3.206\ClipsSemTV", now, forceReauth));
            results.Add(await CheckEngineRpcAsync("playout-206-master", "192.168.3.206", 9550, now, ct));
        }
        else
        {
            foreach (var eng in engines)
            {
                results.Add(CheckTargetShare(opt, eng.DeviceId, eng.IpAddress, eng.TargetClipsUnc, now, forceReauth));
                if (eng.ControlPort > 0)
                    results.Add(await CheckEngineRpcAsync(eng.DeviceId, eng.IpAddress, eng.ControlPort, now, ct));
            }
        }

        _lastResults = results;

        int okCount = results.Count(r => r.Ok);
        int failCount = results.Count - okCount;
        _auditLog.Info("SelfCheck", $"Self-check finished: {okCount}/{results.Count} OK, {failCount} FAILED");
        foreach (var item in results)
        {
            if (item.Ok)
            {
                _logger.LogInformation("[SELF-CHECK OK]   {Name}: {Detail}", item.Name, item.Detail);
                _auditLog.Info("SelfCheck", $"[OK]   {item.Name}: {item.Detail}");
            }
            else
            {
                _logger.LogWarning("[SELF-CHECK FAIL] {Name}: {Detail}", item.Name, item.Detail);
                _auditLog.Warn("SelfCheck", $"[FAIL] {item.Name}: {item.Detail}");
            }
        }

        if (orchOk)
        {
            await _orchestrator.PostAuditAsync(
                severity: failCount > 0 ? "WARN" : "INFO",
                category: "SYSTEM",
                action: "TRANSFER_SERVICE_SELF_CHECK",
                message: $"202 Self-Check: {okCount}/{results.Count} OK" +
                         (failCount > 0 ? $" ({failCount} sorun tespit edildi)" : " (tüm bağlantılar sağlıklı)"),
                targetDevice: opt.NodeId,
                details: new Dictionary<string, object?>
                {
                    ["checks"] = results.Select(r => new { name = r.Name, ok = r.Ok, detail = r.Detail }).ToList()
                },
                ct: ct);
        }

        return results;
    }

    private SelfCheckItem CheckDirectory(string name, string uncPath, DateTime now, bool forceReauth)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
            return new SelfCheckItem(name, false, "Path not configured", now);
        var (ok, detail) = _smbAuth.EnsureConnected(uncPath, forceReauth);
        return new SelfCheckItem(name, ok, detail, now);
    }

    private SelfCheckItem CheckTargetShare(
        TransferServiceOptions opt, string deviceId, string ip, string configuredUnc, DateTime now, bool forceReauth)
    {
        var candidates = new List<string>();
        if (opt.TargetShareOverrides.TryGetValue(deviceId, out string? ov) && !string.IsNullOrWhiteSpace(ov))
            candidates.Add(ov);
        if (!string.IsNullOrWhiteSpace(configuredUnc))
            candidates.Add(configuredUnc);
        if (!string.IsNullOrWhiteSpace(ip))
        {
            candidates.Add($@"\\{ip}\ClipsSemTV");
            candidates.Add($@"\\{ip}\Clips");
        }

        var unique = candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var errors = new List<string>();
        foreach (string dir in unique)
        {
            try
            {
                if (dir.StartsWith(@"\\"))
                {
                    var (ok, detail) = _smbAuth.EnsureConnected(dir, forceReauth);
                    if (!ok) { errors.Add(detail); continue; }
                }
                if (Directory.Exists(dir))
                {
                    string probeFile = Path.Combine(dir, $".bts_writecheck_{Environment.ProcessId}.tmp");
                    try
                    {
                        File.WriteAllText(probeFile, "ok");
                        File.Delete(probeFile);
                        return new SelfCheckItem($"smb_target_{deviceId}", true, $"Read/Write OK: {dir}", now);
                    }
                    catch (Exception wex)
                    {
                        return new SelfCheckItem($"smb_target_{deviceId}", false, $"Read OK but WRITE DENIED on {dir}: {wex.Message}", now);
                    }
                }
            }
            catch (Exception ex) { errors.Add($"{dir}: {ex.Message}"); }
        }
        return new SelfCheckItem($"smb_target_{deviceId}", false, $"Unreachable target share: {string.Join(" | ", errors)}", now);
    }

    private async Task<SelfCheckItem> CheckEngineRpcAsync(
        string deviceId, string ip, int port, DateTime now, CancellationToken ct)
    {
        var snap = await _engineRpc.GetStatusAsync(ip, port, ct);
        if (!snap.Reachable)
            return new SelfCheckItem($"rpc_{deviceId}", false, $"TCP {ip}:{port} unreachable: {snap.Error}", now);

        string diskInfo = snap.ClipsDiskTotalBytes > 0
            ? $", Free={snap.ClipsDiskFreeGb:F1} GB"
            : " (v1.4 - v1.5.0-sync önerilir)";
        return new SelfCheckItem(
            $"rpc_{deviceId}",
            true,
            $"TCP {ip}:{port} OK (State={snap.TransportState}, Dir={snap.ClipsDirectory}{diskInfo})",
            now);
    }
}
