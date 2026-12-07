using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace BroadcastControlUI.Services;

/// <summary>
/// Authenticates UNC shares (e.g. \\172.30.6.70\tv_it) using optional domain credentials
/// (e.g. merkez\tv.admin) when the MCR Controller PC is not logged in with that domain account.
/// </summary>
public static class NetworkShareHelper
{
    private const int RESOURCETYPE_DISK = 1;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;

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

    public static (bool Ok, string Message) EnsureShareConnected(string uncPath, string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
            return (false, "Paylaşım yolu boş.");

        try
        {
            if (Directory.Exists(uncPath))
                return (true, $"Erişim OK: {uncPath}");
        }
        catch { }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return (false, $"Paylaşıma erişilemedi ({uncPath}). Ayarlardan SMB kullanıcı/şifre girebilirsiniz.");

        string shareRoot = ExtractShareRoot(uncPath);
        if (string.IsNullOrEmpty(shareRoot))
            return (false, $"Geçersiz UNC yolu: {uncPath}");

        var nr = new NETRESOURCE
        {
            dwType = RESOURCETYPE_DISK,
            lpRemoteName = shareRoot
        };

        int rc = WNetAddConnection2(ref nr, password, username, 0);
        if (rc == 0 || rc == ERROR_SESSION_CREDENTIAL_CONFLICT)
        {
            if (Directory.Exists(uncPath))
                return (true, $"Erişim OK ({username}): {uncPath}");
            return (false, $"Kimlik doğrulandı fakat klasör bulunamadı: {uncPath}");
        }

        return (false, $"SMB bağlantı hatası ({rc}): {new Win32Exception(rc).Message}");
    }

    private static string ExtractShareRoot(string uncPath)
    {
        string p = uncPath.Trim().Replace('/', '\\');
        if (!p.StartsWith(@"\\")) return "";
        string[] parts = p.Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return "";
        return $@"\\{parts[0]}\{parts[1]}";
    }
}
