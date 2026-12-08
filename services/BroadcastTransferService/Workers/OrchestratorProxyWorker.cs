using System.Net;
using System.Text;
using BroadcastTransferService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BroadcastTransferService.Workers;

/// <summary>
/// Lightweight HTTP reverse proxy on http://+:8091/ -> OrchestratorUrl (http://192.168.100.82:8090).
/// Allows MCR Controller PCs on any broadcast/office VLAN to talk ONLY to 192.168.3.202:8091
/// without ever needing direct firewall/routing access to 192.168.100.82.
/// Security: forwards X-API-Key, X-Actor-User, X-Actor-Device, and real client IP (X-Forwarded-For);
/// 192.168.100.82 still enforces full role-based API key authentication and audit logging.
/// Only /api/v1/* routes are forwarded (never exposes local 127.0.0.1:9560 Config UI!).
/// </summary>
public sealed class OrchestratorProxyWorker : BackgroundService
{
    private readonly LiveConfigStore _cfg;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<OrchestratorProxyWorker> _logger;
    private readonly HttpClient _http;

    public OrchestratorProxyWorker(
        LiveConfigStore cfg,
        FileAuditLogger auditLog,
        ILogger<OrchestratorProxyWorker> logger)
    {
        _cfg = cfg;
        _auditLog = auditLog;
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int port = _cfg.Current.ProxyPort > 0 ? _cfg.Current.ProxyPort : 8091;
        string prefix = $"http://+:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
            _logger.LogInformation("Orchestrator API Proxy listening on {Prefix} -> {Target}",
                prefix, _cfg.Current.OrchestratorUrl);
            _auditLog.Info("ApiProxy", $"Controller API Proxy active on port {port} -> {_cfg.Current.OrchestratorUrl}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start Orchestrator API Proxy on {Prefix}", prefix);
            _auditLog.Error("ApiProxy", $"Failed to start proxy on port {port}: {ex.Message}");
            return;
        }

        using var reg = stoppingToken.Register(() =>
        {
            try { listener.Stop(); } catch { }
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                continue;
            }

            _ = Task.Run(() => ForwardAsync(ctx, stoppingToken), stoppingToken);
        }
    }

    private async Task ForwardAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var resp = ctx.Response;

        try
        {
            string rawPathAndQuery = req.RawUrl ?? "/";
            if (!rawPathAndQuery.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase))
            {
                byte[] msg = Encoding.UTF8.GetBytes("{\"detail\":\"Only /api/v1/* endpoints are proxied\"}");
                resp.StatusCode = 403;
                resp.ContentType = "application/json";
                resp.ContentLength64 = msg.Length;
                await resp.OutputStream.WriteAsync(msg, ct);
                resp.OutputStream.Close();
                return;
            }

            string upstreamBase = (_cfg.Current.OrchestratorUrl ?? "http://192.168.100.82:8090").TrimEnd('/');
            var upstreamUri = new Uri(upstreamBase + rawPathAndQuery);

            using var outReq = new HttpRequestMessage(new HttpMethod(req.HttpMethod), upstreamUri);

            // Forward body for POST/PUT/PATCH
            if (req.HasEntityBody)
            {
                using var ms = new MemoryStream();
                await req.InputStream.CopyToAsync(ms, ct);
                var bodyBytes = ms.ToArray();
                outReq.Content = new ByteArrayContent(bodyBytes);
                if (!string.IsNullOrWhiteSpace(req.ContentType))
                {
                    outReq.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType);
                }
            }

            // Forward auth & actor headers cleanly
            ForwardHeader(req, outReq, "X-API-Key");
            ForwardHeader(req, outReq, "X-Actor-User");
            ForwardHeader(req, outReq, "X-Actor-Device");
            ForwardHeader(req, outReq, "X-Service-Node");
            ForwardHeader(req, outReq, "Accept");

            string clientIp = req.RemoteEndPoint?.Address?.ToString() ?? "";
            if (!string.IsNullOrEmpty(clientIp))
            {
                outReq.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp);
            }

            using var upResp = await _http.SendAsync(outReq, HttpCompletionOption.ResponseHeadersRead, ct);
            byte[] respBytes = await upResp.Content.ReadAsByteArrayAsync(ct);

            resp.StatusCode = (int)upResp.StatusCode;
            if (upResp.Content.Headers.ContentType != null)
            {
                resp.ContentType = upResp.Content.Headers.ContentType.ToString();
            }
            resp.ContentLength64 = respBytes.Length;
            await resp.OutputStream.WriteAsync(respBytes, ct);
            resp.OutputStream.Close();
        }
        catch (Exception ex)
        {
            try
            {
                byte[] err = Encoding.UTF8.GetBytes($"{{\"detail\":\"202 Proxy error: {ex.Message.Replace("\"", "'")}\"}}");
                resp.StatusCode = 502;
                resp.ContentType = "application/json";
                resp.ContentLength64 = err.Length;
                await resp.OutputStream.WriteAsync(err, ct);
                resp.OutputStream.Close();
            }
            catch { }
        }
    }

    private static void ForwardHeader(HttpListenerRequest src, HttpRequestMessage dst, string name)
    {
        string? val = src.Headers[name];
        if (!string.IsNullOrEmpty(val))
        {
            dst.Headers.TryAddWithoutValidation(name, val);
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
