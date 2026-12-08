using System.Net;
using System.Text;
using System.Text.Json;
using BroadcastTransferService.Models;
using BroadcastTransferService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BroadcastTransferService.Workers;

/// <summary>
/// Built-in localhost-only Configuration & Diagnostics Web UI on http://127.0.0.1:9560/
/// Lets operators on 192.168.3.202 view/edit all connections, SMB credentials (plaintext visible),
/// paths, and limits without touching JSON files — saving applies live and runs Self-Check instantly!
/// </summary>
public sealed class ConfigWebUiWorker : BackgroundService
{
    private readonly LiveConfigStore _cfg;
    private readonly StartupSelfCheckService _selfCheck;
    private readonly FileAuditLogger _auditLog;
    private readonly ILogger<ConfigWebUiWorker> _logger;

    public ConfigWebUiWorker(
        LiveConfigStore cfg,
        StartupSelfCheckService selfCheck,
        FileAuditLogger auditLog,
        ILogger<ConfigWebUiWorker> logger)
    {
        _cfg = cfg;
        _selfCheck = selfCheck;
        _auditLog = auditLog;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int port = _cfg.Current.ConfigUiPort > 0 ? _cfg.Current.ConfigUiPort : 9560;
        string prefix = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
            _logger.LogInformation("Local Config Web UI listening on {Url}", prefix);
            _auditLog.Info("ConfigUI", $"Local configuration UI active at {prefix}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start local Config Web UI on {Url}", prefix);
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

            _ = Task.Run(() => HandleRequestAsync(ctx, stoppingToken), stoppingToken);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            string path = req.Url?.AbsolutePath ?? "/";

            if (req.HttpMethod == "GET" && (path == "/" || path == "/index.html"))
            {
                await WriteTextAsync(resp, 200, "text/html; charset=utf-8", HtmlPage);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/state")
            {
                var payload = new
                {
                    config = _cfg.Current,
                    config_path = _cfg.ConfigFilePath,
                    checks = _selfCheck.LastResults,
                    logs = _auditLog.ReadRecentLines(45)
                };
                await WriteJsonAsync(resp, 200, payload);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/test")
            {
                var checks = await _selfCheck.RunAllChecksAsync(ct, forceReauth: true);
                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    checks,
                    logs = _auditLog.ReadRecentLines(45)
                });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/config")
            {
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                string body = await reader.ReadToEndAsync(ct);
                var updated = JsonSerializer.Deserialize<TransferServiceOptions>(
                    body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (updated == null)
                {
                    await WriteJsonAsync(resp, 400, new { ok = false, error = "Geçersiz ayar verisi" });
                    return;
                }

                // Preserve immutable/internal fields if omitted
                var cur = _cfg.Current;
                if (string.IsNullOrWhiteSpace(updated.NodeId)) updated.NodeId = cur.NodeId;
                if (string.IsNullOrWhiteSpace(updated.DisplayName)) updated.DisplayName = cur.DisplayName;
                if (string.IsNullOrWhiteSpace(updated.LogDirectory)) updated.LogDirectory = cur.LogDirectory;
                if (updated.ConfigUiPort <= 0) updated.ConfigUiPort = cur.ConfigUiPort;
                if (updated.ProxyPort <= 0) updated.ProxyPort = cur.ProxyPort;
                if (updated.CopyChunkBytes <= 0) updated.CopyChunkBytes = cur.CopyChunkBytes;
                if (updated.LeaseSeconds <= 0) updated.LeaseSeconds = cur.LeaseSeconds;
                if (updated.PollIntervalMs <= 0) updated.PollIntervalMs = cur.PollIntervalMs;
                if (updated.HeartbeatIntervalSeconds <= 0) updated.HeartbeatIntervalSeconds = cur.HeartbeatIntervalSeconds;

                _cfg.SaveAndApply(updated);
                _auditLog.Info("ConfigUI", "Ayarlar yerel arayüzden güncellendi; bağlantılar yeniden test ediliyor...");

                var checks = await _selfCheck.RunAllChecksAsync(ct, forceReauth: true);
                await WriteJsonAsync(resp, 200, new
                {
                    ok = true,
                    config = _cfg.Current,
                    checks,
                    logs = _auditLog.ReadRecentLines(45)
                });
                return;
            }

            await WriteTextAsync(resp, 404, "text/plain; charset=utf-8", "Not Found");
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(resp, 500, new { ok = false, error = ex.Message });
            }
            catch { }
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object obj)
    {
        string json = JsonSerializer.Serialize(obj);
        await WriteTextAsync(resp, statusCode, "application/json; charset=utf-8", json);
    }

    private static async Task WriteTextAsync(HttpListenerResponse resp, int statusCode, string contentType, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        resp.StatusCode = statusCode;
        resp.ContentType = contentType;
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.OutputStream.Close();
    }

    private const string HtmlPage = """
<!DOCTYPE html>
<html lang="tr">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<title>Broadcast Transfer Servisi (202) — Bağlantı Ayarları</title>
<style>
  * { box-sizing: border-box; font-family: 'Segoe UI', system-ui, sans-serif; }
  body { margin: 0; background: #101319; color: #e5eaf2; padding: 18px; }
  .wrap { max-width: 1080px; margin: 0 auto; }
  h1 { margin: 0 0 4px 0; font-size: 20px; color: #81d4fa; }
  .sub { color: #90a4ae; font-size: 12px; margin-bottom: 14px; }
  .card { background: #181c24; border: 1px solid #2b3342; border-radius: 6px; padding: 14px; margin-bottom: 14px; }
  .card h2 { margin: 0 0 10px 0; font-size: 13px; color: #ffcc80; letter-spacing: .5px; text-transform: uppercase; border-bottom: 1px solid #272f3d; padding-bottom: 6px; }
  .grid2 { display: grid; grid-template-columns: 1fr 1fr; gap: 10px; }
  .grid3 { display: grid; grid-template-columns: 1fr 1fr 1fr; gap: 10px; }
  label { display: block; font-size: 11px; color: #9eb0c2; margin-bottom: 3px; }
  input[type=text], input[type=number] {
    width: 100%; padding: 7px 9px; background: #0e1117; color: #ffffff;
    border: 1px solid #394457; border-radius: 4px; font-family: Consolas, monospace; font-size: 12px;
  }
  input:focus { outline: none; border-color: #42a5f5; }
  .btn-row { display: flex; gap: 10px; flex-wrap: wrap; align-items: center; margin-top: 8px; }
  button {
    padding: 9px 16px; border: none; border-radius: 4px; cursor: pointer;
    font-weight: 600; font-size: 12px; color: #fff; background: #2d3748;
  }
  button.primary { background: #1565c0; }
  button.primary:hover { background: #1976d2; }
  button.success { background: #2e7d32; }
  button.success:hover { background: #388e3c; }
  button.danger { background: #8e2424; padding: 6px 10px; }
  button.small { padding: 6px 10px; font-size: 11px; }
  .check-list { display: grid; grid-template-columns: 1fr 1fr; gap: 6px; }
  .chk { padding: 7px 10px; border-radius: 4px; font-size: 12px; font-family: Consolas, monospace; border: 1px solid; }
  .chk.ok { background: #12291c; border-color: #2e7d32; color: #a5d6a7; }
  .chk.fail { background: #2f1414; border-color: #c62828; color: #ef9a9a; }
  .host-row { display: grid; grid-template-columns: 170px 1fr 1fr auto; gap: 8px; margin-bottom: 6px; align-items: center; }
  pre#logs {
    background: #0b0d12; border: 1px solid #262e3d; border-radius: 4px; padding: 10px;
    font-family: Consolas, monospace; font-size: 11px; color: #cfd8dc;
    max-height: 240px; overflow-y: auto; white-space: pre-wrap; margin: 0;
  }
  #statusMsg { font-size: 12px; font-weight: 600; }
</style>
</head>
<body>
<div class="wrap">
  <h1>📡 Broadcast Transfer Servisi (202) — Bağlantı &amp; Ayar Paneli</h1>
  <div class="sub">Yalnızca yerel sunucu erişimi (<code>127.0.0.1</code>) • Şifreler açık görünür • Kaydedildiğinde servisi yeniden başlatmadan anında uygulanır.</div>

  <div class="card">
    <h2>1. Canlı Bağlantı Kontrol Durumu (Self-Check)</h2>
    <div id="checksBox" class="check-list">Yükleniyor...</div>
    <div class="btn-row">
      <button class="success" onclick="runTest()">🔄 Bağlantıları Şimdi Test Et</button>
      <span id="statusMsg"></span>
    </div>
  </div>

  <div class="card">
    <h2>2. Merkezi Orchestrator (192.168.100.82) &amp; Libero MAM SQL (192.168.3.254)</h2>
    <div class="grid2" style="margin-bottom:10px;">
      <div><label>Orchestrator API URL</label><input type="text" id="orchUrl"/></div>
      <div><label>TRANSFER_API_KEY (192.168.100.82 .env)</label><input type="text" id="orchKey"/></div>
    </div>
    <div class="grid2" style="margin-bottom:10px;">
      <div><label>MAM SQL Sunucu IP</label><input type="text" id="mamServer"/></div>
      <div><label>MAM Veritabanı (DB)</label><input type="text" id="mamDb"/></div>
    </div>
    <div class="grid2">
      <div><label>MAM SQL Kullanıcı Adı</label><input type="text" id="mamUser"/></div>
      <div><label>MAM SQL Şifre (Açık)</label><input type="text" id="mamPass"/></div>
    </div>
  </div>

  <div class="card">
    <h2>3. Medya, Yayın Arşivi, Yayın Listeleri &amp; 206 Hedef Yolları</h2>
    <div class="grid2" style="margin-bottom:10px;">
      <div><label>MAM HighRes Paylaşımı (1. Öncelik)</label><input type="text" id="mamHighResRoot"/></div>
      <div><label>Yayın Arşivi Paylaşımı (2. Öncelik — 172.30.6.70)</label><input type="text" id="archiveRoot"/></div>
    </div>
    <div class="grid2" style="margin-bottom:10px;">
      <div><label>Yayın Listeleri Kök Klasörü</label><input type="text" id="playlistRoot"/></div>
      <div><label>206 Playout Hedef Klip Paylaşımı</label><input type="text" id="target206Share"/></div>
    </div>
    <div class="grid2">
      <div><label>Manifest IP Dönüşümü — Eski IP (ör. 10.34.203.254)</label><input type="text" id="rewriteFrom"/></div>
      <div><label>Manifest IP Dönüşümü — Yeni IP (ör. 172.30.6.70)</label><input type="text" id="rewriteTo"/></div>
    </div>
  </div>

  <div class="card">
    <h2>4. SMB Kullanıcı Adları &amp; Şifreleri (Açık Metin)</h2>
    <div class="grid2" style="margin-bottom:12px;">
      <div><label>Varsayılan SMB Kullanıcı (3.70 &amp; 6.70 Domain)</label><input type="text" id="smbDefaultUser"/></div>
      <div><label>Varsayılan SMB Şifre (Açık)</label><input type="text" id="smbDefaultPass"/></div>
    </div>
    <label style="margin-bottom:6px; color:#81d4fa;">Sunucu Bazlı SMB Hesapları (Workgroup sunucular — örn. 192.168.3.206, ileride 192.168.3.207):</label>
    <div id="hostCredsList"></div>
    <button class="small" style="margin-top:4px;" onclick="addHostRow('', '', '')">+ Yeni Sunucu Hesabı Ekle</button>
  </div>

  <div class="card">
    <h2>5. Transfer Güvenlik Limitleri</h2>
    <div class="grid3">
      <div><label>Maks. Eşzamanlı Transfer</label><input type="number" id="maxConc" min="1" max="4"/></div>
      <div><label>Hız Limiti (MB/sn, 0=Sınırsız)</label><input type="number" id="maxBw" min="0" max="500"/></div>
      <div><label>Min. 206 Disk Boş Alanı (GB)</label><input type="number" id="minDisk" min="10" max="1000"/></div>
    </div>
    <div class="btn-row" style="margin-top:14px;">
      <button class="primary" onclick="saveAndTest()">💾 Kaydet, Uygula ve Bağlantıları Test Et</button>
    </div>
  </div>

  <div class="card">
    <h2>6. Canlı Servis Logları (Son 45 Satır)</h2>
    <pre id="logs">Yükleniyor...</pre>
  </div>
</div>

<script>
let loadedConfig = null;

function esc(s) {
  return String(s ?? '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
}

function addHostRow(ip, user, pass) {
  const div = document.createElement('div');
  div.className = 'host-row';
  div.innerHTML = `
    <input type="text" class="hc-ip" placeholder="192.168.3.206" value="${esc(ip)}"/>
    <input type="text" class="hc-user" placeholder="Kullanıcı adı (ör. Administrator)" value="${esc(user)}"/>
    <input type="text" class="hc-pass" placeholder="Şifre (açık)" value="${esc(pass)}"/>
    <button class="danger" onclick="this.parentElement.remove()">Sil</button>
  `;
  document.getElementById('hostCredsList').appendChild(div);
}

function renderChecks(checks) {
  const box = document.getElementById('checksBox');
  if (!checks || checks.length === 0) {
    box.innerHTML = '<div class="chk">Henüz kontrol sonucu yok.</div>';
    return;
  }
  const okCount = checks.filter(c => c.Ok || c.ok).length;
  box.innerHTML = checks.map(c => {
    const ok = c.Ok ?? c.ok;
    const name = c.Name ?? c.name;
    const detail = c.Detail ?? c.detail;
    return `<div class="chk ${ok ? 'ok' : 'fail'}"><b>${ok ? '✅ [OK]' : '❌ [FAIL]'} ${esc(name)}</b><br/>${esc(detail)}</div>`;
  }).join('');
  const sm = document.getElementById('statusMsg');
  sm.textContent = `Sonuç: ${okCount} / ${checks.length} bağlantı sağlıklı`;
  sm.style.color = okCount === checks.length ? '#81c784' : '#ffcc80';
}

function renderLogs(lines) {
  const pre = document.getElementById('logs');
  pre.textContent = (lines && lines.length) ? lines.join('\n') : '(Henüz log yok)';
  pre.scrollTop = pre.scrollHeight;
}

function fillForm(cfg) {
  loadedConfig = cfg;
  document.getElementById('orchUrl').value = cfg.OrchestratorUrl || '';
  document.getElementById('orchKey').value = cfg.TransferApiKey || '';
  document.getElementById('mamServer').value = cfg.MamSql?.Server || '';
  document.getElementById('mamDb').value = cfg.MamSql?.Database || '';
  document.getElementById('mamUser').value = cfg.MamSql?.User || '';
  document.getElementById('mamPass').value = cfg.MamSql?.Password || '';

  document.getElementById('mamHighResRoot').value = cfg.MamHighResRoot || '\\\\192.168.3.70\\tv_mam\\HighRes';
  document.getElementById('archiveRoot').value = cfg.ArchiveRoot || '\\\\172.30.6.70\\tv_yayin_arsiv';
  document.getElementById('playlistRoot').value = cfg.ManifestWatch?.RootUnc || '\\\\172.30.6.70\\tv_it\\Yayin_Listeleri';
  document.getElementById('target206Share').value = cfg.TargetShareOverrides?.['playout-206-master'] || '\\\\192.168.3.206\\ClipsSemTV';

  const rwKeys = Object.keys(cfg.HostRewrites || {});
  document.getElementById('rewriteFrom').value = rwKeys[0] || '10.34.203.254';
  document.getElementById('rewriteTo').value = rwKeys[0] ? cfg.HostRewrites[rwKeys[0]] : '172.30.6.70';

  document.getElementById('smbDefaultUser').value = cfg.SmbCredentials?.Username || '';
  document.getElementById('smbDefaultPass').value = cfg.SmbCredentials?.Password || '';

  const list = document.getElementById('hostCredsList');
  list.innerHTML = '';
  const hc = cfg.SmbCredentials?.HostCredentials || {};
  const entries = Object.entries(hc);
  if (entries.length === 0) {
    addHostRow('192.168.3.206', '', '');
  } else {
    for (const [ip, pair] of entries) {
      addHostRow(ip, pair.Username || pair.username || '', pair.Password || pair.password || '');
    }
  }

  document.getElementById('maxConc').value = cfg.MaxConcurrentTransfers ?? 2;
  document.getElementById('maxBw').value = cfg.MaxBandwidthMBps ?? 60;
  document.getElementById('minDisk').value = cfg.MinTargetFreeSpaceGb ?? 50;
}

async function loadState() {
  const r = await fetch('/api/state');
  const d = await r.json();
  fillForm(d.config);
  renderChecks(d.checks);
  renderLogs(d.logs);
}

async function runTest() {
  const sm = document.getElementById('statusMsg');
  sm.textContent = 'Bağlantılar test ediliyor...';
  sm.style.color = '#81d4fa';
  const r = await fetch('/api/test', { method: 'POST' });
  const d = await r.json();
  renderChecks(d.checks);
  renderLogs(d.logs);
}

async function saveAndTest() {
  const sm = document.getElementById('statusMsg');
  sm.textContent = 'Kaydediliyor ve test ediliyor...';
  sm.style.color = '#81d4fa';

  const cfg = JSON.parse(JSON.stringify(loadedConfig || {}));
  cfg.OrchestratorUrl = document.getElementById('orchUrl').value.trim();
  cfg.TransferApiKey = document.getElementById('orchKey').value.trim();
  cfg.MamHighResRoot = document.getElementById('mamHighResRoot').value.trim();
  cfg.ArchiveRoot = document.getElementById('archiveRoot').value.trim();

  cfg.MamSql = cfg.MamSql || {};
  cfg.MamSql.Server = document.getElementById('mamServer').value.trim();
  cfg.MamSql.Database = document.getElementById('mamDb').value.trim();
  cfg.MamSql.User = document.getElementById('mamUser').value.trim();
  cfg.MamSql.Password = document.getElementById('mamPass').value;

  cfg.ManifestWatch = cfg.ManifestWatch || { Enabled: true, Channels: ['Semerkand_HD'], PollIntervalSeconds: 60, AutoEnqueueMissing: false };
  cfg.ManifestWatch.RootUnc = document.getElementById('playlistRoot').value.trim();

  cfg.TargetShareOverrides = cfg.TargetShareOverrides || {};
  cfg.TargetShareOverrides['playout-206-master'] = document.getElementById('target206Share').value.trim();

  const rwFrom = document.getElementById('rewriteFrom').value.trim();
  const rwTo = document.getElementById('rewriteTo').value.trim();
  cfg.HostRewrites = {};
  if (rwFrom && rwTo) cfg.HostRewrites[rwFrom] = rwTo;

  cfg.SmbCredentials = {
    Username: document.getElementById('smbDefaultUser').value.trim(),
    Password: document.getElementById('smbDefaultPass').value,
    HostCredentials: {}
  };
  for (const row of document.querySelectorAll('#hostCredsList .host-row')) {
    const ip = row.querySelector('.hc-ip').value.trim();
    const u = row.querySelector('.hc-user').value.trim();
    const p = row.querySelector('.hc-pass').value;
    if (ip) cfg.SmbCredentials.HostCredentials[ip] = { Username: u, Password: p };
  }

  cfg.MaxConcurrentTransfers = parseInt(document.getElementById('maxConc').value || '2', 10);
  cfg.MaxBandwidthMBps = parseFloat(document.getElementById('maxBw').value || '60');
  cfg.MinTargetFreeSpaceGb = parseFloat(document.getElementById('minDisk').value || '50');

  const r = await fetch('/api/config', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(cfg)
  });
  const d = await r.json();
  if (!d.ok) {
    sm.textContent = 'Hata: ' + (d.error || 'Bilinmeyen hata');
    sm.style.color = '#ef9a9a';
    return;
  }
  fillForm(d.config);
  renderChecks(d.checks);
  renderLogs(d.logs);
}

loadState();
</script>
</body>
</html>
""";
}
