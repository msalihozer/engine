using BroadcastTransferService.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BroadcastTransferService.Services;

public sealed record SelfCheckItem(
    string Name,
    bool Ok,
    string Detail,
    DateTime CheckedAtUtc);

/// <summary>
/// Runs comprehensive startup & periodic diagnostics on 192.168.3.202:
///   - Running Windows identity (verifies domain account e.g. merkez\tv.admin vs LocalSystem)
///   - Orchestrator API (192.168.100.82:8090) & API key auth
///   - Libero MAM SQL (192.168.3.254 / LIBEROMAMSK)
///   - SMB Shares (MAM HighRes, Archive 192.168.3.254, Yayin_Listeleri 172.30.6.70, Target 206 Clips)
///   - Target Playout Engine TCP 9550 RPC & disk free space
/// Results are logged locally, published to Orchestrator audit_logs, and attached to heartbeats
/// so Controller and Web Portal can display exact health & remediation hints.
/// </summary>
public sealed class StartupSelfCheckService
{
    private readonly TransferServiceOptions _opt;
    private readonly OrchestratorClient _orchestrator;
    private readonly EngineRpcClient _engineRpc;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<StartupSelfCheckService> _logger;

    private volatile IReadOnlyList<SelfCheckItem> _lastResults = Array.Empty<SelfCheckItem>();
    public IReadOnlyList<SelfCheckItem> LastResults => _lastResults;

    public StartupSelfCheckService(
        IOptions<TransferServiceOptions> options,
        OrchestratorClient orchestrator,
        EngineRpcClient engineRpc,
        SmbShareAuthenticator smbAuth,
        FileAuditLogger auditLog,
        ILogger<StartupSelfCheckService> logger)
    {
        _opt = options.Value;
        _orchestrator = orchestrator;
        _engineRpc = engineRpc;
        _smbAuth = smbAuth;
        _auditLog = auditLog;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SelfCheckItem>> RunAllChecksAsync(CancellationToken ct)
    {
        var results = new List<SelfCheckItem>();
        DateTime now = DateTime.UtcNow;

        // 1. Service Identity & SMB Credential Check
        string identity = $"{Environment.UserDomainName}\\{Environment.UserName}";
        bool isSystem = Environment.UserName.EndsWith("$", StringComparison.OrdinalIgnoreCase) ||
                        Environment.UserName.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase);
        bool identityOk = !isSystem || _smbAuth.HasConfiguredCredentials;
        string identityDetail = isSystem
            ? (_smbAuth.HasConfiguredCredentials
                ? $"Running as {identity} (Workgroup mode + SMB auth as {_opt.SmbCredentials.Username})"
                : $"Running as {identity} without SmbCredentials in appsettings.json!")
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
            orchDetail = $"Connected to {_opt.OrchestratorUrl} ({engines.Count} active engine node)";
        }
        catch (Exception ex)
        {
            orchDetail = $"Orchestrator API error ({_opt.OrchestratorUrl}): {ex.Message}";
        }
        results.Add(new SelfCheckItem("orchestrator_api", orchOk, orchDetail, now));

        // 3. Libero MAM SQL Check
        bool mamOk = false;
        string mamDetail;
        try
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = _opt.MamSql.Server,
                InitialCatalog = _opt.MamSql.Database,
                UserID = _opt.MamSql.User,
                Password = _opt.MamSql.Password,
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
            mamDetail = $"Connected to {_opt.MamSql.Server}/{_opt.MamSql.Database} ({cnt:N0} clips)";
        }
        catch (Exception ex)
        {
            mamDetail = $"MAM SQL error ({_opt.MamSql.Server}/{_opt.MamSql.Database}): {ex.Message}";
        }
        results.Add(new SelfCheckItem("mam_sql", mamOk, mamDetail, now));

        // 4. SMB Share Checks
        results.Add(CheckDirectory("smb_mam_highres", @"\\192.168.3.70\tv_mam\HighRes", now));
        results.Add(CheckDirectory("smb_archive_254", @"\\192.168.3.254\tv_yayin_arsiv", now));
        results.Add(CheckDirectory("smb_playlists_70", _opt.ManifestWatch.RootUnc, now));

        // 5. Target Engine(s) SMB + RPC Check
        if (engines.Count == 0)
        {
            // Still check default 206 even if Orchestrator was unreachable
            results.Add(CheckTarget206Share("playout-206-master", "192.168.3.206", "", now));
            results.Add(await CheckEngineRpcAsync("playout-206-master", "192.168.3.206", 9550, now, ct));
        }
        else
        {
            foreach (var eng in engines)
            {
                results.Add(CheckTarget206Share(eng.DeviceId, eng.IpAddress, eng.TargetClipsUnc, now));
                if (eng.ControlPort > 0)
                    results.Add(await CheckEngineRpcAsync(eng.DeviceId, eng.IpAddress, eng.ControlPort, now, ct));
            }
        }

        _lastResults = results;

        // Log summary locally & to Orchestrator audit
        int okCount = results.Count(r => r.Ok);
        int failCount = results.Count - okCount;
        _auditLog.Info("SelfCheck", $"Startup self-check finished: {okCount}/{results.Count} OK, {failCount} FAILED");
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
                message: $"202 Startup Self-Check: {okCount}/{results.Count} OK" +
                         (failCount > 0 ? $" ({failCount} sorun tespit edildi)" : " (tüm bağlantılar sağlıklı)"),
                targetDevice: _opt.NodeId,
                details: new Dictionary<string, object?>
                {
                    ["checks"] = results.Select(r => new { name = r.Name, ok = r.Ok, detail = r.Detail }).ToList()
                },
                ct: ct);
        }

        return results;
    }

    private SelfCheckItem CheckDirectory(string name, string uncPath, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
            return new SelfCheckItem(name, false, "Path not configured", now);
        var (ok, detail) = _smbAuth.EnsureConnected(uncPath);
        return new SelfCheckItem(name, ok, detail, now);
    }

    private SelfCheckItem CheckTarget206Share(string deviceId, string ip, string configuredUnc, DateTime now)
    {
        var candidates = new List<string>();
        if (_opt.TargetShareOverrides.TryGetValue(deviceId, out string? ov) && !string.IsNullOrWhiteSpace(ov))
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
                    var (ok, detail) = _smbAuth.EnsureConnected(dir);
                    if (!ok) { errors.Add(detail); continue; }
                }
                if (Directory.Exists(dir))
                {
                    // Also verify write permission with a tiny temp probe file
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
