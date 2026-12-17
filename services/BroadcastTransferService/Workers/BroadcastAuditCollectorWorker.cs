using System.Text.Json;
using BroadcastTransferService.Models;
using BroadcastTransferService.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BroadcastTransferService.Workers;

/// <summary>
/// 24/7 Zero-Impact Broadcast Telemetry, As-Run, Overlay & Technical Quality Collector.
/// Polls the Playout Engine (192.168.3.206:9550) every 1 second over TCP RPC and records:
///   1. Every aired clip / commercial / LIVE / SLATE with actual vs planned duration, early-skip detection,
///      dropped frames, audio silence seconds, and max jitter -> 100.82 DB + Sem-Otomasyon-Log CSVs.
///   2. Every graphics overlay (BANNER, LOGO, CLOCK, IMSAKIYE, SUBTITLE) with exact start/end/duration
///      AND which clip + TC was on air when it fired -> 100.82 DB + grafik_bant_logo_log CSV.
///   3. Technical quality alarms (FRAME_DROP, AUDIO_SILENCE, SYNC_JITTER, GENLOCK_UNLOCK, SDI_INPUT_LOST,
///      BYPASS_RELAY, DISK_LOW, CPU_HIGH) -> 100.82 DB + teknik_log CSV.
///   4. System connectivity & node health transitions -> 100.82 DB + sistem_log CSV.
/// </summary>
public sealed class BroadcastAuditCollectorWorker : BackgroundService
{
    private readonly LiveConfigStore _cfg;
    private readonly OrchestratorClient _orch;
    private readonly EngineRpcClient _rpc;
    private readonly SemOtomasyonLogWriter _logWriter;
    private readonly FileAuditLogger _audit;
    private readonly ILogger<BroadcastAuditCollectorWorker> _logger;

    private sealed class ActiveClipTracker
    {
        public string PlaylistItemId { get; set; } = "";
        public string Title { get; set; } = "";
        public string FileName { get; set; } = "";
        public string LplFileId { get; set; } = "";
        public string Category { get; set; } = "";
        public string ItemType { get; set; } = "CLIP";
        public bool IsCommercial { get; set; }
        public string LogoFile { get; set; } = "";
        public long InFrame { get; set; }
        public long OutFrame { get; set; } = -1;
        public double PlannedDurationSec { get; set; }
        public DateTimeOffset StartedAtUtc { get; set; }
        public DateTime StartedAtLocal { get; set; }
        public long StartDroppedFrames { get; set; }
        public int DroppedFramesDelta { get; set; }
        public double AudioSilenceSec { get; set; }
        public int AudioSilenceCount { get; set; }
        public double MaxJitterMs { get; set; }
        public string ErrorDetails { get; set; } = "";
    }

    private sealed class ActiveOverlayTracker
    {
        public string OverlayType { get; set; } = "";
        public string AssetName { get; set; } = "";
        public DateTimeOffset StartedAtUtc { get; set; }
        public DateTime StartedAtLocal { get; set; }
        public string DuringClipTitle { get; set; } = "";
        public string DuringClipFileId { get; set; } = "";
        public string DuringClipTc { get; set; } = "";
        public string Status { get; set; } = "OK";
        public string ErrorMessage { get; set; } = "";
    }

    private sealed class PlaylistItemMeta
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "CLIP";
        public string Title { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string Category { get; set; } = "";
        public string LogoFile { get; set; } = "";
        public long InFrame { get; set; }
        public long OutFrame { get; set; } = -1;
        public long DurationFrames { get; set; }
        public bool FileMissing { get; set; }
        public string ErrorMessage { get; set; } = "";
    }

    private ActiveClipTracker? _activeClip;
    private readonly Dictionary<string, ActiveOverlayTracker> _activeOverlays = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, PlaylistItemMeta> _playlistCache = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastPlaylistFetchUtc = DateTime.MinValue;

    // Hardware & quality edge detection
    private bool _engineWasOnline = true;
    private bool _genlockWasLocked = true;
    private bool _sdiInWasLocked = true;
    private bool _bypassWasEngaged;
    private bool _blackAlarmWasActive;
    private bool _freezeAlarmWasActive;
    private bool _decodeStallWasActive;
    private bool _failsafeLoopWasActive;
    private long _lastAutoSkipCount = -1;
    private long _lastOutputDroppedFrames = -1;
    private double _lastPeakJitterMs = -1;
    private DateTime _silenceRunStartUtc = DateTime.MinValue;
    private bool _silenceAlertRaisedForRun;
    private DateTime _lastJitterAlarmUtc = DateTime.MinValue;
    private DateTime _lastDiskAlarmUtc = DateTime.MinValue;
    private DateTime _lastCpuAlarmUtc = DateTime.MinValue;
    private DateTime _lastEngineLookupUtc = DateTime.MinValue;
    private DateTime _lastRolloverCheckUtc = DateTime.MinValue;
    private readonly Dictionary<long, DateTime> _boundaryReachedAtUtc = new();
    private string _engineDeviceId = "playout-206-master";
    private string _engineHost = "192.168.3.206";
    private int _enginePort = 9550;

    public BroadcastAuditCollectorWorker(
        LiveConfigStore cfg,
        OrchestratorClient orch,
        EngineRpcClient rpc,
        SemOtomasyonLogWriter logWriter,
        FileAuditLogger audit,
        ILogger<BroadcastAuditCollectorWorker> logger)
    {
        _cfg = cfg;
        _orch = orch;
        _rpc = rpc;
        _logWriter = logWriter;
        _audit = audit;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        _logger.LogInformation("BroadcastAuditCollectorWorker started (DB + Sem-Otomasyon-Log).");

        // Log service startup into system_events + sistem_log CSV
        await EmitSystemEventAsync("INFO", "TRANSFER_SERVICE", _cfg.Current.NodeId, "svc-transfer", "SERVICE_START",
            "BroadcastTransferService v2.0.6 (HD + WAY Çift Kanal Transfer, Arşiv İndeks, As-Run & Watchdog Log Toplayıcı) başlatıldı.", stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshEngineTargetIfNeededAsync(stoppingToken);
                await PollOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Audit collector poll cycle error");
            }

            try { await Task.Delay(1000, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RefreshEngineTargetIfNeededAsync(CancellationToken ct)
    {
        if ((DateTime.UtcNow - _lastEngineLookupUtc).TotalSeconds < 60) return;
        _lastEngineLookupUtc = DateTime.UtcNow;
        try
        {
            var devices = await _orch.GetEngineDevicesAsync(ct);
            var master = devices.FirstOrDefault(d =>
                             string.Equals(d.ChannelCode, _cfg.Current.ChannelCode, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(d.Role, "MASTER", StringComparison.OrdinalIgnoreCase))
                         ?? devices.FirstOrDefault(d => string.Equals(d.Role, "MASTER", StringComparison.OrdinalIgnoreCase))
                         ?? devices.FirstOrDefault();
            if (master != null && !string.IsNullOrWhiteSpace(master.IpAddress))
            {
                _engineDeviceId = master.DeviceId;
                _engineHost = master.IpAddress;
                _enginePort = master.ControlPort > 0 ? master.ControlPort : 9550;
            }
        }
        catch { }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        string channel = _cfg.Current.ChannelCode;
        using var statusDoc = await _rpc.CallRawAsync(_engineHost, _enginePort, "system.get_status", new { }, 2500, ct);
        if (statusDoc == null || !GetBool(statusDoc.RootElement, "ok") || !statusDoc.RootElement.TryGetProperty("result", out var r))
        {
            if (_engineWasOnline)
            {
                _engineWasOnline = false;
                await EmitSystemEventAsync("ERROR", "ENGINE", _engineDeviceId, "", "ENGINE_OFFLINE",
                    $"Yayın motoru ({_engineHost}:{_enginePort}) erişilemiyor!", ct);
            }
            return;
        }

        if (!_engineWasOnline)
        {
            _engineWasOnline = true;
            await EmitSystemEventAsync("INFO", "ENGINE", _engineDeviceId, "", "ENGINE_ONLINE",
                $"Yayın motoru ({_engineHost}:{_enginePort}) bağlantısı yeniden sağlandı.", ct);
        }

        DateTime nowLocal = DateTime.Now;
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        string transport = GetString(r, "transport_state");
        string activeSource = GetString(r, "active_source");
        string activeItemId = GetString(r, "active_item_id");
        string activeTitle = GetString(r, "active_item_title");
        string programTc = GetString(r, "program_tc");
        bool liveOverride = GetBool(r, "live_override");
        bool emergencySlate = GetBool(r, "emergency_slate");
        long clipDurFrames = GetLong(r, "clip_duration_frames");
        bool blackAlarmActive = GetBool(r, "black_alarm_active");
        double blackScreenSec = GetDouble(r, "black_screen_sec");
        bool freezeAlarmActive = GetBool(r, "freeze_alarm_active");
        double freezeFrameSec = GetDouble(r, "freeze_frame_sec");
        bool decodeStallActive = GetBool(r, "decode_stall_alarm_active");
        double decodeStallSec = GetDouble(r, "decode_stall_sec");
        bool failsafeLoopActive = GetBool(r, "failsafe_loop_active");
        long autoSkipCount = GetLong(r, "auto_skip_count");

        double vuL = -96.0, vuR = -96.0;
        if (r.TryGetProperty("program_vu_dbfs", out var vuEl) && vuEl.ValueKind == JsonValueKind.Array && vuEl.GetArrayLength() >= 2)
        {
            vuL = vuEl[0].GetDouble();
            vuR = vuEl[1].GetDouble();
        }

        long droppedFrames = 0;
        bool genlockLocked = true;
        bool sdiInLocked = true;
        bool bypassRelay = false;
        double maxJitterMs = 0.0;
        double avgJitterMs = 0.0;
        if (r.TryGetProperty("hardware", out var hw))
        {
            droppedFrames = GetLong(hw, "output_dropped_frames");
            genlockLocked = GetBool(hw, "genlock_locked", true);
            sdiInLocked = GetBool(hw, "sdi_input_locked", true);
            bypassRelay = GetBool(hw, "bypass_relay_engaged", false);
            maxJitterMs = GetDouble(hw, "max_frame_jitter_ms");
            avgJitterMs = GetDouble(hw, "avg_frame_jitter_ms");
        }

        double cpuPct = 0, diskFreeGb = 999;
        if (r.TryGetProperty("system", out var sys))
        {
            cpuPct = GetDouble(sys, "process_cpu_percent");
            diskFreeGb = GetDouble(sys, "clips_disk_free_gb", 999);
        }

        // Determine logical active item key
        string effectiveType = emergencySlate ? "SLATE" : ((liveOverride || activeSource == "LIVE_SDI") ? "LIVE" : "CLIP");
        string effectiveKey = effectiveType switch
        {
            "SLATE" => "EMERGENCY_SLATE",
            "LIVE" => string.IsNullOrWhiteSpace(activeItemId) ? "LIVE_OVERRIDE_SDI" : activeItemId,
            _ => !string.IsNullOrWhiteSpace(activeItemId) ? activeItemId : activeTitle
        };
        bool isPlaying = string.Equals(transport, "PLAYING", StringComparison.OrdinalIgnoreCase) || emergencySlate || liveOverride;

        // Refresh playlist metadata cache periodically or when a new item starts
        if ((_activeClip == null || !string.Equals(_activeClip.PlaylistItemId, effectiveKey, StringComparison.OrdinalIgnoreCase)) ||
            (DateTime.UtcNow - _lastPlaylistFetchUtc).TotalSeconds >= 20)
        {
            await RefreshPlaylistCacheAsync(ct);
        }

        // 1. AS-RUN CLIP / COMMERCIAL TRANSITION TRACKING
        if (isPlaying && !string.IsNullOrWhiteSpace(effectiveKey))
        {
            if (_activeClip == null || !string.Equals(_activeClip.PlaylistItemId, effectiveKey, StringComparison.OrdinalIgnoreCase))
            {
                // Close previous clip cleanly
                if (_activeClip != null)
                {
                    string reason = effectiveType == "SLATE"
                        ? "ABORTED_SLATE"
                        : (effectiveType == "LIVE" && liveOverride ? "ABORTED_LIVE" : "");
                    await FinalizeActiveClipAsync(_activeClip, nowUtc, nowLocal, reason, channel, ct);
                }

                // Start new clip tracker
                _playlistCache.TryGetValue(activeItemId, out var meta);
                string fileName = meta != null ? Path.GetFileName(meta.FilePath) : "";
                string lplId = !string.IsNullOrWhiteSpace(fileName) ? Path.GetFileNameWithoutExtension(fileName) : activeTitle;
                string title = !string.IsNullOrWhiteSpace(activeTitle) ? activeTitle : (meta?.Title ?? effectiveKey);
                string category = meta?.Category ?? "";
                string logoFile = meta?.LogoFile ?? "";
                long plannedFrames = meta is { DurationFrames: > 0 } ? meta.DurationFrames : clipDurFrames;
                if (meta != null && meta.OutFrame > meta.InFrame && meta.OutFrame > 0)
                    plannedFrames = meta.OutFrame - meta.InFrame;

                _activeClip = new ActiveClipTracker
                {
                    PlaylistItemId = effectiveKey,
                    Title = effectiveType == "SLATE" ? "ACİL DURUM EKRANI (SLATE)" : (effectiveType == "LIVE" && string.IsNullOrWhiteSpace(title) ? "CANLI YAYIN (SDI 1)" : title),
                    FileName = fileName,
                    LplFileId = effectiveType == "CLIP" ? lplId : effectiveType,
                    Category = category,
                    ItemType = effectiveType,
                    IsCommercial = effectiveType == "CLIP" && IsCommercialClip(title, fileName, category, logoFile),
                    LogoFile = logoFile,
                    InFrame = meta?.InFrame ?? 0,
                    OutFrame = meta?.OutFrame ?? -1,
                    PlannedDurationSec = plannedFrames > 0 ? Math.Round(plannedFrames / 25.0, 2) : 0.0,
                    StartedAtUtc = nowUtc,
                    StartedAtLocal = nowLocal,
                    StartDroppedFrames = droppedFrames
                };
                _silenceRunStartUtc = DateTime.MinValue;
                _silenceAlertRaisedForRun = false;
            }
            else
            {
                // Same clip still airing -> accumulate quality metrics
                if (maxJitterMs > _activeClip.MaxJitterMs)
                    _activeClip.MaxJitterMs = maxJitterMs;
                if (_lastOutputDroppedFrames >= 0 && droppedFrames > _lastOutputDroppedFrames)
                    _activeClip.DroppedFramesDelta += (int)(droppedFrames - _lastOutputDroppedFrames);

                // Audio silence detection during active playback (not during emergency slate)
                double thresh = _cfg.Current.AudioSilenceThresholdDbfs;
                double alertSec = _cfg.Current.AudioSilenceAlertSeconds;
                if (effectiveType != "SLATE" && vuL <= thresh && vuR <= thresh)
                {
                    if (_silenceRunStartUtc == DateTime.MinValue)
                    {
                        _silenceRunStartUtc = DateTime.UtcNow;
                        _silenceAlertRaisedForRun = false;
                    }
                    else
                    {
                        double dur = (DateTime.UtcNow - _silenceRunStartUtc).TotalSeconds;
                        _activeClip.AudioSilenceSec += 1.0;
                        if (!_silenceAlertRaisedForRun && dur >= alertSec)
                        {
                            _silenceAlertRaisedForRun = true;
                            _activeClip.AudioSilenceCount++;
                            await EmitTechnicalEventAsync(nowLocal, channel, "WARN", "AUDIO_SILENCE",
                                _activeClip.Title, _activeClip.LplFileId, dur, Math.Max(vuL, vuR),
                                $"Ses sessizliği tespit edildi ({dur:F1} sn, L:{vuL:F1} dBFS / R:{vuR:F1} dBFS) — Klip: {_activeClip.Title}", ct);
                        }
                    }
                }
                else
                {
                    _silenceRunStartUtc = DateTime.MinValue;
                    _silenceAlertRaisedForRun = false;
                }
            }
        }
        else if (_activeClip != null && string.Equals(transport, "STOPPED", StringComparison.OrdinalIgnoreCase))
        {
            await FinalizeActiveClipAsync(_activeClip, nowUtc, nowLocal, "SKIPPED_EARLY", channel, ct);
            _activeClip = null;
        }

        // 2. GRAPHICS / OVERLAY TRACKING (BANNER, LOGO, CLOCK, IMSAKIYE, SUBTITLE)
        if (r.TryGetProperty("graphics", out var gfx))
        {
            string curClipTitle = _activeClip?.Title ?? activeTitle;
            string curClipFileId = _activeClip?.LplFileId ?? "";

            await TrackOverlayLayerAsync("BANNER",
                GetBool(gfx, "banner_enabled") && GetBool(gfx, "banner_playing", true),
                Path.GetFileName(GetString(gfx, "banner_file")),
                GetString(gfx, "banner_error"),
                nowUtc, nowLocal, channel, curClipTitle, curClipFileId, programTc, ct);

            await TrackOverlayLayerAsync("LOGO",
                GetBool(gfx, "logo_enabled"),
                Path.GetFileName(GetString(gfx, "logo_file")),
                GetString(gfx, "logo_error"),
                nowUtc, nowLocal, channel, curClipTitle, curClipFileId, programTc, ct);

            await TrackOverlayLayerAsync("CLOCK",
                GetBool(gfx, "clock_enabled"),
                "Canlı Saat",
                "",
                nowUtc, nowLocal, channel, curClipTitle, curClipFileId, programTc, ct);

            await TrackOverlayLayerAsync("IMSAKIYE",
                GetBool(gfx, "html_enabled"),
                string.IsNullOrWhiteSpace(GetString(gfx, "html_status")) ? "İmsakiye HTML" : GetString(gfx, "html_status"),
                "",
                nowUtc, nowLocal, channel, curClipTitle, curClipFileId, programTc, ct);

            string subTxt = GetString(gfx, "subtitle_text");
            string subSummary = subTxt.Length > 120 ? subTxt.Substring(0, 120) + "…" : subTxt;
            await TrackOverlayLayerAsync("SUBTITLE",
                GetBool(gfx, "subtitle_enabled"),
                subSummary,
                "",
                nowUtc, nowLocal, channel, curClipTitle, curClipFileId, programTc, ct);
        }

        // 3. TECHNICAL QUALITY & HARDWARE ALARMS
        string ctxTitle = _activeClip?.Title ?? activeTitle;
        string ctxFile = _activeClip?.LplFileId ?? "";

        if (_lastOutputDroppedFrames >= 0 && droppedFrames > _lastOutputDroppedFrames)
        {
            long delta = droppedFrames - _lastOutputDroppedFrames;
            await EmitTechnicalEventAsync(nowLocal, channel, delta >= 5 ? "ERROR" : "WARN", "FRAME_DROP",
                ctxTitle, ctxFile, delta / 25.0, delta,
                $"SDI 1 çıkışında {delta} kare kaybı (DROP) algılandı (Toplam: {droppedFrames}) — Klip: {ctxTitle}", ct);
        }
        _lastOutputDroppedFrames = droppedFrames;

        // Only raise SYNC_JITTER when peak jitter STRICTLY increases (not repeating an old startup high-water mark!)
        // or when rolling average jitter itself is dangerously high (>15 ms).
        if (_lastPeakJitterMs < 0)
        {
            _lastPeakJitterMs = maxJitterMs; // Seed initial baseline without false startup alarm
        }
        else if ((maxJitterMs > _lastPeakJitterMs + 1.0 && maxJitterMs > 28.0) ||
                 (avgJitterMs > 15.0 && (DateTime.UtcNow - _lastJitterAlarmUtc).TotalSeconds > 120))
        {
            _lastPeakJitterMs = Math.Max(_lastPeakJitterMs, maxJitterMs);
            _lastJitterAlarmUtc = DateTime.UtcNow;
            await EmitTechnicalEventAsync(nowLocal, channel, "WARN", "SYNC_JITTER",
                ctxTitle, ctxFile, 0, maxJitterMs,
                $"Yeni kare zamanlama sapması (Jitter): Tepe {maxJitterMs:F1} ms / Ort {avgJitterMs:F1} ms — Klip: {ctxTitle}", ct);
        }
        else if (maxJitterMs < _lastPeakJitterMs)
        {
            // Engine restarted and reset counters
            _lastPeakJitterMs = maxJitterMs;
        }

        if (_genlockWasLocked && !genlockLocked)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "ERROR", "GENLOCK_UNLOCK",
                ctxTitle, ctxFile, 0, 0, "AJA Referans / Genlock kilidi koptu!", ct);
        }
        _genlockWasLocked = genlockLocked;

        if (effectiveType == "LIVE" && _sdiInWasLocked && !sdiInLocked)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "SDI_INPUT_LOST",
                ctxTitle, ctxFile, 0, 0, "Canlı yayın sırasında SDI giriş sinyali kayboldu!", ct);
        }
        _sdiInWasLocked = sdiInLocked;

        if (!_bypassWasEngaged && bypassRelay)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "BYPASS_RELAY",
                ctxTitle, ctxFile, 0, 1, "Donanım Bypass Rölesi devreye girdi!", ct);
        }
        _bypassWasEngaged = bypassRelay;

        // Self-Healing Video Watchdog & Failsafe Intro Alarms (v1.5.3 Engine)
        if (!_blackAlarmWasActive && blackAlarmActive)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "BLACK_SCREEN",
                ctxTitle, ctxFile, blackScreenSec, blackScreenSec,
                $"Yayında siyah ekran algılandı ({blackScreenSec:F1} sn) — Klip: {ctxTitle}", ct);
        }
        _blackAlarmWasActive = blackAlarmActive;

        if (!_freezeAlarmWasActive && freezeAlarmActive)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "FREEZE_FRAME",
                ctxTitle, ctxFile, freezeFrameSec, freezeFrameSec,
                $"Yayın görüntüsü dondu ({freezeFrameSec:F1} sn) — Klip: {ctxTitle}", ct);
        }
        _freezeAlarmWasActive = freezeAlarmActive;

        if (!_decodeStallWasActive && decodeStallActive)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "DECODE_STALL",
                ctxTitle, ctxFile, decodeStallSec, decodeStallSec,
                $"Dekoder kilitlenmesi / buffer durması algılandı ({decodeStallSec:F1} sn) — Klip: {ctxTitle}", ct);
        }
        _decodeStallWasActive = decodeStallActive;

        if (_lastAutoSkipCount < 0)
        {
            _lastAutoSkipCount = autoSkipCount;
        }
        else if (autoSkipCount > _lastAutoSkipCount)
        {
            long skippedDelta = autoSkipCount - _lastAutoSkipCount;
            _lastAutoSkipCount = autoSkipCount;
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "AUTO_SKIP_RECOVERY",
                ctxTitle, ctxFile, 0, skippedDelta,
                $"Otomatik kurtarma: Sorunlu klip atlandı (+{skippedDelta}), sıradaki yayına geçildi — Aktif: {ctxTitle}", ct);
        }
        else if (autoSkipCount < _lastAutoSkipCount)
        {
            _lastAutoSkipCount = autoSkipCount;
        }

        if (!_failsafeLoopWasActive && failsafeLoopActive)
        {
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "FAILSAFE_INTRO_ACTIVE",
                ctxTitle, ctxFile, 0, 1,
                $"Acil dolgu (Semerkand Intro döngüsü) yayına girdi! Kaynak: {activeSource}", ct);
        }
        _failsafeLoopWasActive = failsafeLoopActive;

        if (diskFreeGb < _cfg.Current.MinTargetFreeSpaceGb && (DateTime.UtcNow - _lastDiskAlarmUtc).TotalMinutes > 10)
        {
            _lastDiskAlarmUtc = DateTime.UtcNow;
            await EmitTechnicalEventAsync(nowLocal, channel, "CRITICAL", "DISK_LOW",
                ctxTitle, ctxFile, 0, diskFreeGb,
                $"206 Clips diski kritik seviyede: {diskFreeGb:F1} GB boş alan kaldı!", ct);
        }

        if (cpuPct > 85.0 && (DateTime.UtcNow - _lastCpuAlarmUtc).TotalMinutes > 5)
        {
            _lastCpuAlarmUtc = DateTime.UtcNow;
            await EmitTechnicalEventAsync(nowLocal, channel, "WARN", "CPU_HIGH",
                ctxTitle, ctxFile, 0, cpuPct,
                $"206 yayın motoru CPU kullanımı yüksek: %{cpuPct:F1}", ct);
        }

        // 4. LIST-BASED BROADCAST ROLLOVER AUTO-PURGE
        // Only purges previous day's DONE items AFTER the newly appended day's list has actually gone ON-AIR stably!
        if (isPlaying && !string.IsNullOrWhiteSpace(activeItemId) &&
            (DateTime.UtcNow - _lastRolloverCheckUtc).TotalSeconds >= 10)
        {
            _lastRolloverCheckUtc = DateTime.UtcNow;
            await CheckAndExecuteListRolloverPurgeAsync(channel, activeItemId, ct);
        }
    }

    private async Task CheckAndExecuteListRolloverPurgeAsync(string channel, string activeItemId, CancellationToken ct)
    {
        var pending = await _orch.GetPendingRolloverBoundariesAsync(channel, ct);
        if (pending.Count == 0) return;

        using var doc = await _rpc.CallRawAsync(_engineHost, _enginePort, "playlist.get", new { }, 3000, ct);
        if (doc == null || !GetBool(doc.RootElement, "ok")) return;
        if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("items", out var itemsEl)) return;

        var orderedItems = new List<(string Id, string State)>();
        foreach (var it in itemsEl.EnumerateArray())
            orderedItems.Add((GetString(it, "id"), GetString(it, "state")));

        int activeIdx = orderedItems.FindIndex(x => string.Equals(x.Id, activeItemId, StringComparison.OrdinalIgnoreCase));
        if (activeIdx < 0) return;

        foreach (var b in pending)
        {
            int boundIdx = orderedItems.FindIndex(x => string.Equals(x.Id, b.FirstItemId, StringComparison.OrdinalIgnoreCase));
            if (boundIdx < 0)
            {
                // Boundary item no longer exists in playlist (manually deleted or cleared)
                if ((DateTimeOffset.UtcNow - b.CreatedAt).TotalHours >= 2)
                {
                    await _orch.CompleteRolloverBoundaryAsync(b.Id, "EXPIRED", 0, ct);
                    _boundaryReachedAtUtc.Remove(b.Id);
                }
                continue;
            }

            if (activeIdx < boundIdx)
            {
                // Previous day's list is STILL airing (even if past midnight!) -> DO NOT TOUCH ANYTHING!
                _boundaryReachedAtUtc.Remove(b.Id);
                continue;
            }

            // Active item is AT or PAST the new list's first item -> require 15s stable playback before purging
            if (!_boundaryReachedAtUtc.TryGetValue(b.Id, out var reachedAt))
            {
                _boundaryReachedAtUtc[b.Id] = DateTime.UtcNow;
                continue;
            }
            if ((DateTime.UtcNow - reachedAt).TotalSeconds < 15) continue;

            // Safely remove ONLY State == "DONE" items strictly above the new list's boundary index
            int removed = 0;
            for (int i = 0; i < boundIdx; i++)
            {
                if (!string.Equals(orderedItems[i].State, "DONE", StringComparison.OrdinalIgnoreCase))
                    continue;
                using var rmDoc = await _rpc.CallRawAsync(_engineHost, _enginePort, "playlist.remove", new { item_id = orderedItems[i].Id }, 2000, ct);
                if (rmDoc != null && GetBool(rmDoc.RootElement, "ok"))
                    removed++;
            }

            await _orch.CompleteRolloverBoundaryAsync(b.Id, "COMPLETED", removed, ct);
            _boundaryReachedAtUtc.Remove(b.Id);

            string label = string.IsNullOrWhiteSpace(b.ListLabel) ? b.BroadcastDate : b.ListLabel;
            await EmitSystemEventAsync("INFO", "PLAYLIST", _engineDeviceId, "svc-transfer", "LIST_ROLLOVER_PURGE",
                $"Yeni yayın listesine geçildi ({label}) — önceki güne ait {removed} BİTTİ satırı otomatik temizlendi.", ct);
            _audit.Info("Rollover", $"Liste geçiş temizliği tamamlandı ({label}): {removed} geçmiş BİTTİ satırı silindi.");

            // Refresh once and exit loop so indices stay consistent
            break;
        }
    }

    private async Task TrackOverlayLayerAsync(
        string overlayType,
        bool isEnabled,
        string assetName,
        string errorMsg,
        DateTimeOffset nowUtc,
        DateTime nowLocal,
        string channel,
        string duringClipTitle,
        string duringClipFileId,
        string duringClipTc,
        CancellationToken ct)
    {
        _activeOverlays.TryGetValue(overlayType, out var existing);
        bool hasAssetChanged = existing != null && isEnabled &&
                               !string.Equals(existing.AssetName, assetName, StringComparison.OrdinalIgnoreCase);

        if (existing != null && (!isEnabled || hasAssetChanged))
        {
            // Close previous overlay interval
            double durSec = Math.Max(0.1, Math.Round((nowUtc - existing.StartedAtUtc).TotalSeconds, 2));
            string status = string.IsNullOrWhiteSpace(existing.ErrorMessage) ? "OK" : "ERROR";

            _logWriter.AppendOverlayEvent(
                existing.StartedAtLocal, nowLocal, channel,
                existing.OverlayType, existing.AssetName, durSec,
                existing.DuringClipTitle, existing.DuringClipFileId, existing.DuringClipTc,
                overlayType == "LOGO" ? "AUTO_RULE" : "OPERATOR", status, existing.ErrorMessage);

            await _orch.PostOverlayEventAsync(new
            {
                broadcast_date = existing.StartedAtLocal.ToString("yyyy-MM-dd"),
                channel_code = channel,
                device_id = _engineDeviceId,
                overlay_type = existing.OverlayType,
                asset_name = existing.AssetName,
                started_at = existing.StartedAtUtc,
                ended_at = nowUtc,
                duration_sec = durSec,
                during_clip_title = existing.DuringClipTitle,
                during_clip_file_id = existing.DuringClipFileId,
                during_clip_tc = existing.DuringClipTc,
                triggered_by = overlayType == "LOGO" ? "AUTO_RULE" : "OPERATOR",
                status,
                error_message = existing.ErrorMessage
            }, ct);

            _activeOverlays.Remove(overlayType);
        }

        if (isEnabled && !_activeOverlays.ContainsKey(overlayType))
        {
            _activeOverlays[overlayType] = new ActiveOverlayTracker
            {
                OverlayType = overlayType,
                AssetName = string.IsNullOrWhiteSpace(assetName) ? overlayType : assetName,
                StartedAtUtc = nowUtc,
                StartedAtLocal = nowLocal,
                DuringClipTitle = duringClipTitle,
                DuringClipFileId = duringClipFileId,
                DuringClipTc = duringClipTc,
                ErrorMessage = errorMsg
            };
        }
        else if (isEnabled && _activeOverlays.TryGetValue(overlayType, out var cur) && !string.IsNullOrWhiteSpace(errorMsg))
        {
            cur.ErrorMessage = errorMsg;
            cur.Status = "ERROR";
        }
    }

    private async Task FinalizeActiveClipAsync(
        ActiveClipTracker clip,
        DateTimeOffset endUtc,
        DateTime endLocal,
        string overrideStatus,
        string channel,
        CancellationToken ct)
    {
        double actualSec = Math.Max(0.1, Math.Round((endUtc - clip.StartedAtUtc).TotalSeconds, 2));
        if (actualSec < 0.8 && clip.ItemType == "CLIP" && string.IsNullOrEmpty(overrideStatus))
            return; // Ignore sub-second transient cue artifacts

        string status = overrideStatus;
        if (string.IsNullOrEmpty(status))
        {
            if (clip.ItemType == "CLIP" && clip.PlannedDurationSec >= 6.0 && actualSec < clip.PlannedDurationSec - 3.0)
                status = "SKIPPED_EARLY";
            else
                status = "COMPLETED";
        }

        _logWriter.AppendClipAsRun(
            clip.StartedAtLocal, endLocal, channel,
            clip.Title, clip.LplFileId, clip.Category, clip.ItemType, clip.IsCommercial,
            clip.PlannedDurationSec, actualSec, status,
            clip.DroppedFramesDelta, clip.AudioSilenceSec, clip.AudioSilenceCount,
            clip.MaxJitterMs, clip.LogoFile, clip.ErrorDetails);

        await _orch.PostAsRunEventAsync(new
        {
            broadcast_date = clip.StartedAtLocal.ToString("yyyy-MM-dd"),
            channel_code = channel,
            device_id = _engineDeviceId,
            playlist_item_id = clip.PlaylistItemId,
            lpl_file_id = clip.LplFileId,
            file_name = clip.FileName,
            title = clip.Title,
            category = clip.Category,
            item_type = clip.ItemType,
            is_commercial = clip.IsCommercial,
            logo_file = clip.LogoFile,
            started_at = clip.StartedAtUtc,
            ended_at = endUtc,
            planned_duration_sec = clip.PlannedDurationSec,
            actual_duration_sec = actualSec,
            in_frame = clip.InFrame,
            out_frame = clip.OutFrame,
            completion_status = status,
            dropped_frames = clip.DroppedFramesDelta,
            audio_silence_sec = Math.Round(clip.AudioSilenceSec, 2),
            audio_silence_count = clip.AudioSilenceCount,
            max_jitter_ms = Math.Round(clip.MaxJitterMs, 2),
            av_sync_drift_ms = 0.0,
            error_details = clip.ErrorDetails
        }, ct);

        _audit.Info("AsRun",
            $"{(clip.IsCommercial ? "[REKLAM]" : "[KLIP]")} {clip.Title} | {clip.StartedAtLocal:HH:mm:ss}->{endLocal:HH:mm:ss} ({actualSec:F1}s/{clip.PlannedDurationSec:F1}s) | {status} | Drop:{clip.DroppedFramesDelta} Sessiz:{clip.AudioSilenceSec:F0}s");
    }

    private async Task EmitTechnicalEventAsync(
        DateTime localTime,
        string channel,
        string severity,
        string eventType,
        string duringClipTitle,
        string duringClipFileId,
        double durationSec,
        double metricValue,
        string message,
        CancellationToken ct)
    {
        _logWriter.AppendTechnicalEvent(localTime, channel, severity, eventType, duringClipTitle, durationSec, metricValue, message);
        await _orch.PostTechnicalEventAsync(new
        {
            broadcast_date = localTime.ToString("yyyy-MM-dd"),
            channel_code = channel,
            device_id = _engineDeviceId,
            event_type = eventType,
            severity,
            during_clip_title = duringClipTitle,
            during_clip_file_id = duringClipFileId,
            duration_sec = Math.Round(durationSec, 2),
            metric_value = Math.Round(metricValue, 2),
            message
        }, ct);
        _audit.Warn("Technical", $"[{eventType}] {message}");
    }

    private async Task EmitSystemEventAsync(
        string severity,
        string component,
        string deviceId,
        string actorUser,
        string eventType,
        string message,
        CancellationToken ct)
    {
        DateTime now = DateTime.Now;
        _logWriter.AppendSystemEvent(now, _cfg.Current.ChannelCode, severity, component, deviceId, actorUser, eventType, message);
        await _orch.PostSystemEventAsync(new
        {
            broadcast_date = now.ToString("yyyy-MM-dd"),
            device_id = deviceId,
            component,
            severity,
            event_type = eventType,
            actor_user = actorUser,
            message
        }, ct);
    }

    private async Task RefreshPlaylistCacheAsync(CancellationToken ct)
    {
        _lastPlaylistFetchUtc = DateTime.UtcNow;
        using var doc = await _rpc.CallRawAsync(_engineHost, _enginePort, "playlist.get", new { }, 2500, ct);
        if (doc == null || !GetBool(doc.RootElement, "ok")) return;
        if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("items", out var items)) return;

        var map = new Dictionary<string, PlaylistItemMeta>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items.EnumerateArray())
        {
            string id = GetString(it, "id");
            if (string.IsNullOrEmpty(id)) continue;
            map[id] = new PlaylistItemMeta
            {
                Id = id,
                Type = GetString(it, "type"),
                Title = GetString(it, "title"),
                FilePath = GetString(it, "file_path"),
                Category = GetString(it, "category"),
                LogoFile = GetString(it, "logo_file"),
                InFrame = GetLong(it, "in_frame"),
                OutFrame = GetLong(it, "out_frame"),
                DurationFrames = GetLong(it, "duration_frames"),
                FileMissing = GetBool(it, "file_missing"),
                ErrorMessage = GetString(it, "error_message")
            };
        }
        _playlistCache = map;
    }

    private static bool IsCommercialClip(string title, string fileName, string category, string logoFile)
    {
        string all = $"{title} {fileName} {category} {logoFile}".ToLowerInvariant();
        return all.Contains("reklam") ||
               all.Contains("commercial") ||
               all.Contains("spot_") ||
               all.Contains("_spot") ||
               all.Contains("sponsor");
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static bool GetBool(JsonElement el, string prop, bool def = false) =>
        el.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;

    private static long GetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long x) ? x : 0;

    private static double GetDouble(JsonElement el, string prop, double def = 0.0) =>
        el.TryGetProperty(prop, out var v) && v.TryGetDouble(out double x) ? x : def;
}
