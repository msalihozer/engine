using System.IO;
using System.Text.Json;
using System.Windows;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private string _activeEngineHost = "";
    private int _activeEnginePort = 9550;
    private bool _isOnBackupEngine;

    // Automatic reconnect & failover state machine
    private int _reconnectAttemptCount;
    private DateTime _nextReconnectAttemptUtc = DateTime.MinValue;
    private string _reconnectStatusDetail = "";
    private bool _resumeInProgress;

    // Preserve true clip elapsed TC display when a clip is auto-resumed via in_frame seek
    private string _resumedClipItemId = "";
    private long _resumedClipBaseOffsetFrames;

    // Continuous playback & playlist snapshot for seamless "resume from where it left off"
    private sealed class PlaylistSnapshotItem
    {
        public string Id { get; init; } = "";
        public string Type { get; init; } = "CLIP";
        public string Title { get; init; } = "";
        public string FilePath { get; init; } = "";
        public long InFrame { get; init; }
        public long OutFrame { get; init; }
        public long DurationFrames { get; init; }
        public bool Loop { get; init; }
        public string State { get; init; } = "READY";
        public string LogoFile { get; init; } = "";
        public string Category { get; init; } = "";
    }

    private bool _snapHasState;
    private bool _snapWasPlaying;
    private bool _snapWasLiveOverride;
    private string _snapActiveItemId = "";
    private string _snapActiveTitle = "";
    private string _snapActiveFilePath = "";
    private long _snapActiveInFrame;
    private long _snapActiveOutFrame;
    private long _snapClipCurrentFrame;
    private long _snapClipTotalFrames;
    private DateTime _snapCapturedUtc = DateTime.MinValue;
    private List<PlaylistSnapshotItem> _snapPlaylist = new();

    // Active CG overlay snapshot for backup/restart recovery
    private bool _snapLogoOn;
    private string _snapLogoFile = "";
    private bool _snapClockOn;
    private bool _snapBannerOn;
    private string _snapBannerFile = "";
    private bool _snapSubtitleOn;
    private bool _snapHtmlOn;

    private string ActiveEngineHost => string.IsNullOrWhiteSpace(_activeEngineHost) ? _settings.EngineHost : _activeEngineHost;
    private int ActiveEnginePort => _activeEnginePort > 0 ? _activeEnginePort : _settings.EnginePort;

    private bool HasDistinctBackupEngine()
    {
        if (string.IsNullOrWhiteSpace(_settings.BackupEngineHost)) return false;
        int bp = _settings.BackupEnginePort > 0 ? _settings.BackupEnginePort : 9550;
        bool sameHost = string.Equals(_settings.BackupEngineHost.Trim(), _settings.EngineHost.Trim(), StringComparison.OrdinalIgnoreCase);
        return !(sameHost && bp == _settings.EnginePort);
    }

    private void CapturePlaybackSnapshot(EngineStatusDto st)
    {
        _snapHasState = true;
        _snapWasPlaying = string.Equals(st.TransportState, "PLAYING", StringComparison.OrdinalIgnoreCase);
        _snapWasLiveOverride = st.LiveOverride;
        _snapActiveItemId = st.ActiveItemId ?? "";
        _snapActiveTitle = st.ActiveItemTitle ?? "";
        _snapClipCurrentFrame = Math.Max(0, st.ClipCurrentFrame);
        _snapClipTotalFrames = Math.Max(0, st.ClipTotalFrames);
        _snapCapturedUtc = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(_snapActiveItemId))
        {
            var curItem = _playlist.FirstOrDefault(x => string.Equals(x.Id, _snapActiveItemId, StringComparison.OrdinalIgnoreCase));
            if (curItem != null)
            {
                _snapActiveFilePath = curItem.FilePath ?? "";
                _snapActiveInFrame = curItem.InFrame;
                _snapActiveOutFrame = curItem.OutFrame;
            }
        }

        if (st.Graphics != null)
        {
            _snapLogoOn = st.Graphics.LogoEnabled;
            if (!string.IsNullOrWhiteSpace(st.Graphics.LogoFile)) _snapLogoFile = st.Graphics.LogoFile;
            _snapClockOn = st.Graphics.ClockEnabled;
            _snapBannerOn = st.Graphics.BannerEnabled;
            if (!string.IsNullOrWhiteSpace(st.Graphics.BannerFile)) _snapBannerFile = st.Graphics.BannerFile;
            _snapSubtitleOn = st.Graphics.SubtitleEnabled;
            _snapHtmlOn = st.Graphics.HtmlEnabled;
        }
    }

    private void CapturePlaylistSnapshot()
    {
        if (_playlist.Count == 0) return;

        var list = new List<PlaylistSnapshotItem>(_playlist.Count);
        foreach (var it in _playlist)
        {
            list.Add(new PlaylistSnapshotItem
            {
                Id = it.Id ?? "",
                Type = it.Type ?? "CLIP",
                Title = it.Title ?? "",
                FilePath = it.FilePath ?? "",
                InFrame = it.InFrame,
                OutFrame = it.OutFrame,
                DurationFrames = it.DurationFrames,
                Loop = it.Loop,
                State = it.State ?? "READY",
                LogoFile = it.LogoFile ?? "",
                Category = it.Category ?? ""
            });
        }
        _snapPlaylist = list;

        if (!string.IsNullOrWhiteSpace(_snapActiveItemId))
        {
            var cur = list.FirstOrDefault(x => string.Equals(x.Id, _snapActiveItemId, StringComparison.OrdinalIgnoreCase));
            if (cur != null)
            {
                _snapActiveFilePath = cur.FilePath;
                _snapActiveInFrame = cur.InFrame;
                _snapActiveOutFrame = cur.OutFrame;
            }
        }
    }

    private async Task<bool> ConnectToTargetEngineAsync(string host, int port, bool isBackup, bool allowAutoResume)
    {
        bool ok = await _rpc.ConnectAsync(host, port, timeoutMs: 1500);
        if (!ok) return false;

        // Verify engine actually speaks our BroadcastEngineService RPC protocol
        var statusResp = await _rpc.CallAsync("system.get_status", timeoutMs: 2500);
        if (!statusResp.Ok)
        {
            _rpc.Disconnect();
            return false;
        }

        var st = JsonSerializer.Deserialize<EngineStatusDto>(statusResp.Result.GetRawText());
        if (st == null)
        {
            _rpc.Disconnect();
            return false;
        }

        _activeEngineHost = host;
        _activeEnginePort = port;
        _isOnBackupEngine = isBackup;
        _reconnectAttemptCount = 0;
        _reconnectStatusDetail = "";

        UpdateConnectionIndicator(true);
        string tag = isBackup ? "YEDEK MOTOR" : "ANA MOTOR";
        _ctrlLog.Info("Connection", $"{tag} bağlandı: {host}:{port} (Durum: {st.TransportState})");

        await _rpc.CallAsync("playlist.verify_files", timeoutMs: 5000);
        await RefreshPlaylistAsync();
        await RefreshHardwareConfigAsync();
        await RefreshGraphicsAllAsync();
        await RefreshLocalClipsAsync(false);
        await RefreshLogsAsync();

        if (allowAutoResume && !_resumeInProgress)
        {
            await ResumePlaybackFromSnapshotAsync(st, isBackup);
        }
        else
        {
            ApplyStatus(st);
        }

        _ = RunAllSystemChecksAsync();
        RefreshVisibleLogs();
        return true;
    }

    private async Task HandleDisconnectedTickAsync()
    {
        // Throttle reconnect attempts cleanly (every ~2.2 seconds)
        if (DateTime.UtcNow < _nextReconnectAttemptUtc)
            return;

        _reconnectAttemptCount++;
        _nextReconnectAttemptUtc = DateTime.UtcNow.AddMilliseconds(2200);

        bool backupEnabled = _settings.AutoFailoverToBackup && HasDistinctBackupEngine();
        string primaryHost = _settings.EngineHost.Trim();
        int primaryPort = _settings.EnginePort > 0 ? _settings.EnginePort : 9550;
        string backupHost = _settings.BackupEngineHost.Trim();
        int backupPort = _settings.BackupEnginePort > 0 ? _settings.BackupEnginePort : 9550;

        // Strategy:
        // - Attempts 1 & 2 (first ~4s): retry Primary fast so brief glitches/restarts don't jump prematurely to Backup.
        // - Attempt 3+: if Backup is configured & enabled, alternate Backup (odd) <-> Primary (even).
        // - If no Backup is configured: continuously retry Primary until it returns.
        bool tryBackupThisCycle = backupEnabled && _reconnectAttemptCount >= 3 && (_reconnectAttemptCount % 2 == 1);

        if (tryBackupThisCycle)
        {
            _reconnectStatusDetail = $"Ana motor ({primaryHost}:{primaryPort}) yanıt vermiyor → YEDEK motor deneniyor ({backupHost}:{backupPort}, deneme #{_reconnectAttemptCount})...";
            UpdateConnectionIndicator(false);
            if (_reconnectAttemptCount == 3)
            {
                _ctrlLog.Warn("Failover", $"Ana motor erişilemiyor — YEDEK yayın motoru deneniyor: {backupHost}:{backupPort}");
                RefreshVisibleLogs();
            }

            bool okBackup = await ConnectToTargetEngineAsync(backupHost, backupPort, isBackup: true, allowAutoResume: true);
            if (okBackup)
            {
                _ctrlLog.Warn("Failover", $"⚡ OTOMATİK YEDEK GEÇİŞİ BAŞARILI: {backupHost}:{backupPort}");
                BottomStatusLeft.Text = $"⚡ YEDEK YAYIN MOTORUNA OTOMATİK GEÇİLDİ ({backupHost}:{backupPort})";
                RefreshVisibleLogs();
                return;
            }

            _reconnectStatusDetail = $"Yedek motor ({backupHost}:{backupPort}) erişilemedi — Ana motor ({primaryHost}:{primaryPort}) tekrar denenecek (#{_reconnectAttemptCount})";
            UpdateConnectionIndicator(false);
        }
        else
        {
            string backupHint = backupEnabled
                ? $" | Yedek ({backupHost}:{backupPort}) beklemede"
                : " | Yedek yok, otomatik yeniden bağlanılıyor";
            _reconnectStatusDetail = $"Ana motor ({primaryHost}:{primaryPort}) yeniden bağlanılıyor (deneme #{_reconnectAttemptCount}){backupHint}";
            UpdateConnectionIndicator(false);

            bool okPrimary = await ConnectToTargetEngineAsync(primaryHost, primaryPort, isBackup: false, allowAutoResume: true);
            if (okPrimary)
            {
                _ctrlLog.Info("Connection", $"✓ Ana motora otomatik yeniden bağlanıldı: {primaryHost}:{primaryPort}");
                BottomStatusLeft.Text = $"✓ Ana yayın motoruna yeniden bağlanıldı ({primaryHost}:{primaryPort})";
                RefreshVisibleLogs();
            }
        }
    }

    private async Task ResumePlaybackFromSnapshotAsync(EngineStatusDto currentStatus, bool switchedToBackup)
    {
        if (!_snapHasState) return;
        _resumeInProgress = true;
        try
        {
            bool targetAlreadyPlaying = string.Equals(currentStatus.TransportState, "PLAYING", StringComparison.OrdinalIgnoreCase);

            // Safety Rule #1: NEVER interrupt an engine that is already ON-AIR (e.g., short network glitch or hot mirror backup)
            if (targetAlreadyPlaying || currentStatus.LiveOverride)
            {
                _ctrlLog.Info("Failover", switchedToBackup
                    ? $"Yedek motor zaten YAYINDA ({currentStatus.ActiveItemTitle}) — kesintisiz senkronize edildi."
                    : $"Ana motor zaten YAYINDA ({currentStatus.ActiveItemTitle}) — kesintisiz devam ediliyor.");
                ApplyStatus(currentStatus);
                return;
            }

            // Safety Rule #2: If operator had intentionally STOPPED playout before disconnect, respect STOPPED state
            if (!_snapWasPlaying && !_snapWasLiveOverride)
            {
                ApplyStatus(currentStatus);
                return;
            }

            double offlineSec = _snapCapturedUtc == DateTime.MinValue
                ? 0.0
                : Math.Max(0.0, (DateTime.UtcNow - _snapCapturedUtc).TotalSeconds);
            long offlineFrames = (long)Math.Round(offlineSec * 25.0);

            // Case A: Live SDI override was active before disconnect -> re-engage LIVE immediately
            if (_snapWasLiveOverride)
            {
                await _rpc.CallAsync("transport.take_live", new { enabled = true }, timeoutMs: 4000);
                await RestoreActiveOverlaysAfterRecoveryAsync();
                _ctrlLog.Warn("Failover", $"🔴 Bağlantı kurtarıldı — CANLI SDI yayını kaldığı yerden otomatik devam ettirildi ({ActiveEngineHost}:{ActiveEnginePort}).");
                BottomStatusLeft.Text = "🔴 CANLI SDI yayını kaldığı yerden otomatik devam ettirildi.";
                return;
            }

            // Case B: Playout clip was active before disconnect -> compute exact clip & frame offset for RIGHT NOW
            // 1) If target engine playlist is empty (cold backup or wiped state), push remaining items from snapshot first
            if (_playlist.Count == 0 && _snapPlaylist.Count > 0)
            {
                await PushRemainingSnapshotPlaylistAndResumeAsync(offlineFrames, offlineSec);
                await RestoreActiveOverlaysAfterRecoveryAsync();
                return;
            }

            // 2) Target engine already has a playlist (e.g. primary restarted with state_file, or pre-loaded backup)
            if (_playlist.Count > 0)
            {
                int matchIdx = FindMatchingPlaylistIndex(_playlist, _snapActiveItemId, _snapActiveFilePath);
                if (matchIdx < 0)
                {
                    // Pick first non-finished item as fallback
                    matchIdx = _playlist.ToList().FindIndex(x =>
                        !string.Equals(x.State, "FINISHED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(x.State, "DONE", StringComparison.OrdinalIgnoreCase));
                    if (matchIdx < 0) matchIdx = 0;
                }

                var (targetIdx, resumeInFrame) = ResolveExactResumeTarget(
                    _playlist.Select(x => (x.Type, x.InFrame, x.OutFrame, x.DurationFrames)).ToList(),
                    matchIdx,
                    _snapClipCurrentFrame + offlineFrames);

                var targetItem = _playlist[targetIdx];
                long origInFrame = targetItem.InFrame;

                if (!string.Equals(targetItem.Type, "LIVE", StringComparison.OrdinalIgnoreCase) &&
                    resumeInFrame > targetItem.InFrame)
                {
                    await _rpc.CallAsync("playlist.update_item", new
                    {
                        item_id = targetItem.Id,
                        in_frame = resumeInFrame
                    }, timeoutMs: 4000);
                    _resumedClipItemId = targetItem.Id;
                    _resumedClipBaseOffsetFrames = Math.Max(0, resumeInFrame - origInFrame);
                }
                else
                {
                    _resumedClipItemId = "";
                    _resumedClipBaseOffsetFrames = 0;
                }

                var jumpResp = await _rpc.CallAsync("transport.jump", new { item_id = targetItem.Id }, timeoutMs: 5000);
                if (!jumpResp.Ok)
                {
                    await _rpc.CallAsync("transport.play", timeoutMs: 4000);
                }

                await RestoreActiveOverlaysAfterRecoveryAsync();
                await RefreshPlaylistAsync(forceRebuild: true);

                string tc = FramesToDotTc(resumeInFrame);
                _ctrlLog.Warn("Failover",
                    $"▶ KALDIĞI YERDEN OTOMATİK DEVAM ({ActiveEngineHost}:{ActiveEnginePort}): {targetItem.NameText} @ {tc} (Kesinti telafisi: +{offlineSec:F1} sn)");
                BottomStatusLeft.Text = $"▶ Kaldığı yerden devam: {targetItem.NameText} ({tc})";
            }
        }
        catch (Exception ex)
        {
            _ctrlLog.Error("Failover", $"Kaldığı yerden devam ettirme hatası: {ex.Message}");
        }
        finally
        {
            _resumeInProgress = false;
        }
    }

    private async Task PushRemainingSnapshotPlaylistAndResumeAsync(long offlineFrames, double offlineSec)
    {
        int startIdx = FindMatchingSnapshotIndex(_snapPlaylist, _snapActiveItemId, _snapActiveFilePath);
        if (startIdx < 0) startIdx = 0;

        var (targetIdx, resumeInFrame) = ResolveExactResumeTarget(
            _snapPlaylist.Select(x => (x.Type, x.InFrame, x.OutFrame, x.DurationFrames)).ToList(),
            startIdx,
            _snapClipCurrentFrame + offlineFrames);

        string firstNewItemId = "";
        string targetTitle = _snapPlaylist[targetIdx].Title;
        long origTargetIn = _snapPlaylist[targetIdx].InFrame;
        var batchPayload = new List<object>(_snapPlaylist.Count - targetIdx);

        for (int i = targetIdx; i < _snapPlaylist.Count; i++)
        {
            var src = _snapPlaylist[i];
            bool isLive = string.Equals(src.Type, "LIVE", StringComparison.OrdinalIgnoreCase);
            long inF = (!isLive && i == targetIdx) ? resumeInFrame : src.InFrame;
            string fileRef = isLive ? "" : (string.IsNullOrWhiteSpace(src.FilePath) ? src.Title : Path.GetFileName(src.FilePath));
            batchPayload.Add(new
            {
                is_live = isLive,
                path = fileRef,
                title = isLive && string.IsNullOrWhiteSpace(src.Title) ? "CANLI YAYIN (SDI)" : src.Title,
                in_frame = inF,
                out_frame = src.OutFrame,
                loop = src.Loop,
                logo_file = src.LogoFile ?? "",
                category = src.Category ?? "",
                allow_missing = true,
                expected_duration_frames = src.DurationFrames
            });
        }

        var batchResp = await _rpc.CallAsync("playlist.add_batch", new { items = batchPayload }, timeoutMs: 25000);
        if (batchResp.Ok)
        {
            if (batchResp.Result.TryGetProperty("first_item_id", out var fidEl))
                firstNewItemId = fidEl.GetString() ?? "";
        }
        else
        {
            for (int i = targetIdx; i < _snapPlaylist.Count; i++)
            {
                var src = _snapPlaylist[i];
                RpcResponse addResp;
                if (string.Equals(src.Type, "LIVE", StringComparison.OrdinalIgnoreCase))
                {
                    addResp = await _rpc.CallAsync("playlist.add_live", new
                    {
                        title = string.IsNullOrWhiteSpace(src.Title) ? "CANLI YAYIN (SDI)" : src.Title,
                        duration_frames = src.DurationFrames,
                        logo_file = src.LogoFile ?? ""
                    }, timeoutMs: 6000);
                }
                else
                {
                    long inF = (i == targetIdx) ? resumeInFrame : src.InFrame;
                    string fileRef = string.IsNullOrWhiteSpace(src.FilePath) ? src.Title : Path.GetFileName(src.FilePath);
                    addResp = await _rpc.CallAsync("playlist.add_clip", new
                    {
                        path = fileRef,
                        title = src.Title,
                        in_frame = inF,
                        out_frame = src.OutFrame,
                        loop = src.Loop,
                        logo_file = src.LogoFile ?? "",
                        category = src.Category ?? "",
                        allow_missing = true,
                        expected_duration_frames = src.DurationFrames
                    }, timeoutMs: 6000);
                }

                if (i == targetIdx && addResp.Ok && addResp.Result.TryGetProperty("item_id", out var idEl))
                {
                    firstNewItemId = idEl.GetString() ?? "";
                }
            }
        }

        await _rpc.CallAsync("playlist.verify_files", timeoutMs: 12000);

        if (!string.IsNullOrEmpty(firstNewItemId))
        {
            if (resumeInFrame > origTargetIn)
            {
                _resumedClipItemId = firstNewItemId;
                _resumedClipBaseOffsetFrames = Math.Max(0, resumeInFrame - origTargetIn);
            }
            var jr = await _rpc.CallAsync("transport.jump", new { item_id = firstNewItemId }, timeoutMs: 5000);
            if (!jr.Ok) await _rpc.CallAsync("transport.play", timeoutMs: 4000);
        }
        else
        {
            await _rpc.CallAsync("transport.play", timeoutMs: 4000);
        }

        await RefreshPlaylistAsync(forceRebuild: true);
        string tc = FramesToDotTc(resumeInFrame);
        _ctrlLog.Warn("Failover",
            $"▶ YEDEK/YENİ MOTOR AKTARIMI & DEVAM ({ActiveEngineHost}:{ActiveEnginePort}): {_snapPlaylist.Count - targetIdx} klip yüklendi → {targetTitle} @ {tc} (+{offlineSec:F1} sn)");
        BottomStatusLeft.Text = $"▶ Kaldığı yerden devam ({ActiveEngineHost}): {targetTitle} ({tc})";
    }

    private async Task RestoreActiveOverlaysAfterRecoveryAsync()
    {
        try
        {
            if (_snapLogoOn && !string.IsNullOrWhiteSpace(_snapLogoFile))
            {
                await _rpc.CallAsync("graphics.set_logo", new { enabled = true, file_path = _snapLogoFile }, timeoutMs: 3000);
            }
            if (_snapClockOn)
            {
                await SendClockUpdateAsync(true);
            }
            if (_snapSubtitleOn && !string.IsNullOrWhiteSpace(CgSubtitleTextBox.Text))
            {
                await SendSubtitleUpdateAsync(true);
            }
            if (_snapHtmlOn && !string.IsNullOrWhiteSpace(CgHtmlUrlBox.Text))
            {
                await SendHtmlUpdateAsync(true, forceReload: false);
            }
            if (_snapBannerOn && !string.IsNullOrWhiteSpace(_snapBannerFile))
            {
                await _rpc.CallAsync("graphics.set_banner", new { enabled = true, file_path = _snapBannerFile }, timeoutMs: 3000);
            }
        }
        catch { }
    }

    private static int FindMatchingPlaylistIndex(IList<PlaylistItemDto> list, string itemId, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(itemId))
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Id, itemId, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        string fileName = string.IsNullOrWhiteSpace(filePath) ? "" : Path.GetFileName(filePath);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            for (int i = 0; i < list.Count; i++)
            {
                string cand = string.IsNullOrWhiteSpace(list[i].FilePath) ? "" : Path.GetFileName(list[i].FilePath);
                if (string.Equals(cand, fileName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(list[i].State, "FINISHED", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        return -1;
    }

    private static int FindMatchingSnapshotIndex(IList<PlaylistSnapshotItem> list, string itemId, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(itemId))
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Id, itemId, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        string fileName = string.IsNullOrWhiteSpace(filePath) ? "" : Path.GetFileName(filePath);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            for (int i = 0; i < list.Count; i++)
            {
                string cand = string.IsNullOrWhiteSpace(list[i].FilePath) ? "" : Path.GetFileName(list[i].FilePath);
                if (string.Equals(cand, fileName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        return -1;
    }

    private static (int TargetIndex, long ResumeInFrame) ResolveExactResumeTarget(
        IList<(string Type, long InFrame, long OutFrame, long DurationFrames)> items,
        int startIndex,
        long skipFramesFromStart)
    {
        if (items.Count == 0) return (0, 0);
        int idx = Math.Clamp(startIndex, 0, items.Count - 1);
        long remaining = Math.Max(0, skipFramesFromStart);

        while (idx < items.Count)
        {
            var it = items[idx];
            if (string.Equals(it.Type, "LIVE", StringComparison.OrdinalIgnoreCase))
                return (idx, 0);

            long baseIn = Math.Max(0, it.InFrame);
            long effectiveOut = (it.OutFrame > baseIn)
                ? it.OutFrame
                : (it.DurationFrames > baseIn ? it.DurationFrames : 0);
            long playable = effectiveOut > baseIn ? (effectiveOut - baseIn) : it.DurationFrames;

            if (playable <= 0)
                return (idx, baseIn);

            // Still at least 1 second (25 frames) left in this clip -> resume right inside it
            if (remaining < playable - 25)
                return (idx, baseIn + remaining);

            // This clip would have already ended during the outage -> advance to next item if available
            if (idx + 1 < items.Count)
            {
                remaining -= playable;
                idx++;
                continue;
            }

            // Last clip in playlist: start near the tail or from baseIn
            return (idx, baseIn);
        }

        return (items.Count - 1, Math.Max(0, items[^1].InFrame));
    }

    private async void ReturnPrimaryEngineBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isOnBackupEngine && _rpc.IsConnected)
        {
            SetBackupStatusText.Text = $"✓ Zaten Ana Yayın Motoruna ({_settings.EngineHost}:{_settings.EnginePort}) bağlısınız.";
            SetBackupStatusText.Foreground = ThemeOkBrush;
            return;
        }

        if (MessageBox.Show(
                $"Controller bağlantısını ANA yayın motoruna ({_settings.EngineHost}:{_settings.EnginePort}) geri döndürmek istiyor musunuz?",
                "Ana Motora Dönüş Onayı", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
            return;

        bool ok = await ConnectToTargetEngineAsync(_settings.EngineHost, _settings.EnginePort, isBackup: false, allowAutoResume: true);
        SetBackupStatusText.Text = ok
            ? $"✓ Ana yayın motoruna dönüldü ({_settings.EngineHost}:{_settings.EnginePort})."
            : $"⚠ Ana yayın motoruna ({_settings.EngineHost}:{_settings.EnginePort}) ulaşılamadı.";
        SetBackupStatusText.Foreground = ok ? ThemeOkBrush : ThemeErrBrush;
    }
}
