using System.ComponentModel;
using System.Runtime.InteropServices;
using BroadcastTransferService.Models;
using Microsoft.Extensions.Logging;

namespace BroadcastTransferService.Services;

/// <summary>
/// Authenticates UNC shares (e.g. \\192.168.3.70\tv_mam, \\172.30.6.70\tv_yayin_arsiv,
/// \\192.168.3.206\ClipsSemTV, \\172.30.6.70\tv_it) from a workgroup Windows Service
/// (running as LocalSystem) using default or per-host SMB credentials from LiveConfigStore.
/// </summary>
public sealed class SmbShareAuthenticator
{
    private const int RESOURCETYPE_DISK = 1;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;

    private readonly LiveConfigStore _cfg;
    private readonly ILogger<SmbShareAuthenticator> _logger;
    private readonly object _sync = new();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(
        ref NETRESOURCE netResource, string? password, string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(
        string lpName, int dwFlags, bool fForce);

    public SmbShareAuthenticator(
        LiveConfigStore cfg,
        ILogger<SmbShareAuthenticator> logger)
    {
        _cfg = cfg;
        _logger = logger;
    }

    public bool HasConfiguredCredentials
    {
        get
        {
            var creds = _cfg.Current.SmbCredentials;
            return (!string.IsNullOrWhiteSpace(creds.Username) && !string.IsNullOrWhiteSpace(creds.Password)) ||
                   creds.HostCredentials.Values.Any(v => !string.IsNullOrWhiteSpace(v.Username));
        }
    }

    private (string Username, string Password) ResolveCredentialsForHost(string host)
    {
        var creds = _cfg.Current.SmbCredentials;
        if (!string.IsNullOrWhiteSpace(host) &&
            creds.HostCredentials.TryGetValue(host, out var pair) &&
            !string.IsNullOrWhiteSpace(pair.Username))
        {
            return (pair.Username.Trim(), pair.Password ?? "");
        }
        return (creds.Username?.Trim() ?? "", creds.Password ?? "");
    }

    public void DisconnectShare(string uncPath)
    {
        string shareRoot = ExtractShareRoot(uncPath);
        if (string.IsNullOrEmpty(shareRoot)) return;
        lock (_sync)
        {
            try { WNetCancelConnection2(shareRoot, 0, true); } catch { }
        }
    }

    public (bool Ok, string Detail) EnsureConnected(string uncPath, bool forceReauth = false)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
            return (false, "Empty UNC path");

        string shareRoot = ExtractShareRoot(uncPath);
        string host = ExtractHost(uncPath);
        if (string.IsNullOrEmpty(shareRoot))
            return (false, $"Invalid UNC path: {uncPath}");

        if (!forceReauth)
        {
            try
            {
                if (Directory.Exists(uncPath))
                    return (true, $"Accessible: {uncPath}");
            }
            catch { }
        }

        var (user, pass) = ResolveCredentialsForHost(host);
        if (string.IsNullOrWhiteSpace(user))
            return (false, $"Not accessible ({uncPath}) and no SMB credentials configured for host {host}");

        lock (_sync)
        {
            if (forceReauth)
            {
                try { WNetCancelConnection2(shareRoot, 0, true); } catch { }
            }
            else
            {
                try
                {
                    if (Directory.Exists(uncPath))
                        return (true, $"Accessible: {uncPath}");
                }
                catch { }
            }

            var nr = new NETRESOURCE
            {
                dwType = RESOURCETYPE_DISK,
                lpRemoteName = shareRoot
            };

            int rc = WNetAddConnection2(ref nr, pass, user, 0);
            if (rc == ERROR_SESSION_CREDENTIAL_CONFLICT)
            {
                // Drop stale session and retry once with current credentials
                try { WNetCancelConnection2(shareRoot, 0, true); } catch { }
                rc = WNetAddConnection2(ref nr, pass, user, 0);
            }

            if (rc == 0 || rc == ERROR_SESSION_CREDENTIAL_CONFLICT)
            {
                try
                {
                    if (Directory.Exists(uncPath))
                    {
                        _logger.LogInformation("SMB authenticated to {Share} as {User}", shareRoot, user);
                        return (true, $"Authenticated ({user}): {uncPath}");
                    }
                    return (false, $"SMB authenticated to {shareRoot} ({user}) but path missing: {uncPath}");
                }
                catch (Exception ex)
                {
                    return (false, $"SMB verify error on {uncPath}: {ex.Message}");
                }
            }

            string errMsg = new Win32Exception(rc).Message;
            _logger.LogWarning("WNetAddConnection2 failed for {Share} as {User}: ({Rc}) {Err}",
                shareRoot, user, rc, errMsg);
            return (false, $"SMB auth failed as '{user}' ({rc}: {errMsg}) for {shareRoot}");
        }
    }

    public static string ExtractHost(string uncPath)
    {
        string p = uncPath.Trim().Replace('/', '\\');
        if (!p.StartsWith(@"\\")) return "";
        string[] parts = p.Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 1 ? parts[0] : "";
    }

    public static string ExtractShareRoot(string uncPath)
    {
        string p = uncPath.Trim().Replace('/', '\\');
        if (!p.StartsWith(@"\\")) return "";
        string[] parts = p.Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return "";
        return $@"\\{parts[0]}\{parts[1]}";
    }
}
