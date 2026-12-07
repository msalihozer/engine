using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private OrchestratorApiService? _orch;
    private readonly ObservableCollection<DailySyncRow> _dailyVisibleRows = new();
    private List<DailySyncRow> _dailyAllRows = new();
    private DailyManifestLoadResult? _currentManifest;
    private long? _currentOrchestratorPlaylistId;
    private bool _dailySyncPollBusy;

    private void InitializeDailySyncFeature()
    {
        _orch = new OrchestratorApiService(_settings);
        DailySyncGrid.ItemsSource = _dailyVisibleRows;
        DailySyncDatePicker.SelectedDate = DateTime.Today;
        DailySyncChannelCombo.Text = string.IsNullOrWhiteSpace(_settings.PlaylistChannelCode)
            ? "Semerkand_HD"
            : _settings.PlaylistChannelCode;
    }

    private void ApplyOrchestratorSettingsToUi()
    {
        SetOrchUrlBox.Text = _settings.OrchestratorUrl;
        SetOrchApiKeyBox.Text = _settings.OrchestratorApiKey;
        SetPlaylistChannelBox.Text = _settings.PlaylistChannelCode;
        SetCtrlDeviceIdBox.Text = _settings.ControllerDeviceId;
        SetPlaylistShareBox.Text = _settings.PlaylistShareRoot;
        SetSmbUserBox.Text = _settings.SmbUsername;
        SetSmbPassBox.Password = _settings.GetSmbPassword();
    }

    // =========================================================================
    // AUTOMATIC STARTUP & ENGINE-CONNECT HEALTH CHECKS (5 NODES)
    // =========================================================================

    private async Task RunAllSystemChecksAsync()
    {
        var details = new List<string>();
        bool anyIssue = false;

        // 1. Engine 206 check
        bool engOk = _rpc.IsConnected;
        string engTxt = engOk ? $"206: OK" : "206: OFFLINE";
        if (engOk)
        {
            var verifyResp = await _rpc.CallAsync("playlist.verify_files");
            if (verifyResp.Ok && verifyResp.Result.TryGetProperty("missing_count", out var mcEl))
            {
                int miss = mcEl.GetInt32();
                if (miss > 0)
                {
                    engTxt = $"206: {miss} EKSİK";
                    details.Add($"206 Playlist'te {miss} eksik dosya var.");
                    anyIssue = true;
                }
            }
        }
        else
        {
            details.Add($"206 Engine ({_settings.EngineHost}:{_settings.EnginePort}) erişilemedi.");
            anyIssue = true;
        }
        SetHealthBadge(BadgeCheckEngine, TxtCheckEngine, engTxt, engOk && !engTxt.Contains("EKSİK"), engOk && engTxt.Contains("EKSİK"));

        // 2. Orchestrator 82 & Transfer Service 202 check
        bool orchOk = false;
        bool xferOk = false;
        bool xferDegraded = false;
        string xferBadgeText = "202 Xfer: --";

        if (_orch != null)
        {
            var (ok, msg, devices) = await _orch.CheckHealthAndDevicesAsync();
            orchOk = ok;
            TopOrchBadge.Text = ok ? "ORCH: BAĞLI" : "ORCH: HATA";
            TopOrchBadge.Foreground = ok ? Brushes.LightGreen : Brushes.OrangeRed;
            SetOrchStatusText.Text = msg;

            if (!ok)
            {
                details.Add(msg);
                anyIssue = true;
            }
            else
            {
                await _orch.SendControllerHeartbeatAsync(engOk);
                var xfer = devices.FirstOrDefault(d =>
                    string.Equals(d.DeviceType, "TRANSFER_SERVICE", StringComparison.OrdinalIgnoreCase));
                if (xfer != null)
                {
                    xferOk = xfer.Status == "ONLINE";
                    xferDegraded = xfer.Status == "DEGRADED";
                    xferBadgeText = $"202 Xfer: {xfer.Status}";
                    TopTransfer202Badge.Text = xferBadgeText;
                    TopTransfer202Badge.Foreground = xferOk ? Brushes.LightGreen : (xferDegraded ? Brushes.Orange : Brushes.OrangeRed);

                    // Surface any remote 202 startup_checks failures directly in the Controller!
                    if (xfer.TelemetryJson.ValueKind == JsonValueKind.Object &&
                        xfer.TelemetryJson.TryGetProperty("startup_checks", out var scEl) &&
                        scEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var chk in scEl.EnumerateArray())
                        {
                            bool cok = chk.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                            if (!cok)
                            {
                                string cname = chk.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                                string cdet = chk.TryGetProperty("detail", out var dEl) ? (dEl.GetString() ?? "") : "";
                                details.Add($"202 [{cname}]: {cdet}");
                                anyIssue = true;
                            }
                        }
                    }

                    if (!xferOk && !xferDegraded)
                    {
                        details.Add("202 BroadcastTransferService çevrimdışı (OFFLINE).");
                        anyIssue = true;
                    }
                }
                else
                {
                    xferBadgeText = "202 Xfer: KAYIT YOK";
                    TopTransfer202Badge.Text = xferBadgeText;
                    TopTransfer202Badge.Foreground = Brushes.Orange;
                    anyIssue = true;
                }
            }
        }
        SetHealthBadge(BadgeCheckOrch, TxtCheckOrch, orchOk ? "82 Orch: OK" : "82 Orch: HATA", orchOk, false);
        SetHealthBadge(BadgeCheck202, TxtCheck202, xferBadgeText, xferOk, xferDegraded);

        // 3. Libero MAM SQL 254 check
        var (mamOk, mamMsg, _) = await _mam.TestConnectionAsync();
        SetHealthBadge(BadgeCheckMam, TxtCheckMam, mamOk ? "254 MAM: OK" : "254 MAM: HATA", mamOk, false);
        if (!mamOk) { details.Add(mamMsg); anyIssue = true; }

        // 4. Playlist SMB share (\\172.30.6.70\tv_it\Yayin_Listeleri) check
        var (smbOk, smbMsg) = await Task.Run(() =>
            NetworkShareHelper.EnsureShareConnected(
                _settings.PlaylistShareRoot, _settings.SmbUsername, _settings.GetSmbPassword()));
        SetHealthBadge(BadgeCheckSmb, TxtCheckSmb, smbOk ? "70 Liste: OK" : "70 Liste: HATA", smbOk, false);
        if (!smbOk) { details.Add(smbMsg); anyIssue = true; }

        DailyHealthDetailsText.Text = details.Count == 0
            ? $"✓ Tüm sistem kontrolleri başarılı ({DateTime.Now:HH:mm:ss})."
            : string.Join(Environment.NewLine, details.Take(6));
        DailyHealthDetailsText.Foreground = anyIssue ? Brushes.Khaki : Brushes.LightGreen;

        UpdateDailySyncRailDot(anyIssue);
        _ctrlLog.Info("HealthCheck", anyIssue
            ? $"Sistem kontrolü uyarılarla tamamlandı: {string.Join(" | ", details)}"
            : "Tüm sistem kontrolleri (206, 82, 202, 254 MAM, 70 SMB) başarılı.");
    }

    private static void SetHealthBadge(Border badge, TextBlock txt, string text, bool ok, bool warn)
    {
        txt.Text = text;
        if (ok)
        {
            badge.Background = new SolidColorBrush(Color.FromRgb(25, 66, 38));
            txt.Foreground = Brushes.LightGreen;
        }
        else if (warn)
        {
            badge.Background = new SolidColorBrush(Color.FromRgb(74, 52, 16));
            txt.Foreground = Brushes.Khaki;
        }
        else
        {
            badge.Background = new SolidColorBrush(Color.FromRgb(78, 24, 24));
            txt.Foreground = Brushes.LightCoral;
        }
    }

    private void UpdateDailySyncRailDot(bool hasWarningOrError)
    {
        bool activeTransfer = _dailyAllRows.Any(r => r.Status is "AKTARILIYOR" or "DOĞRULANIYOR" or "KUYRUKTA");
        Brush brush = activeTransfer
            ? new SolidColorBrush(Color.FromRgb(33, 150, 243))
            : hasWarningOrError
                ? new SolidColorBrush(Color.FromRgb(239, 83, 80))
                : new SolidColorBrush(Color.FromRgb(0, 230, 118));
        DotRailDailySync.Background = brush;
        WinDailySyncDot.Background = brush;
    }

    private async void RunStartupHealthChecksBtn_Click(object sender, RoutedEventArgs e)
    {
        DailyHealthDetailsText.Text = "Tüm sistem kontrolleri çalıştırılıyor...";
        await RunAllSystemChecksAsync();
    }

    private async void OpenSettingsFromSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        await OpenToolWindowAsync("SETTINGS");
    }

    private async void SaveOrchSmbSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.OrchestratorUrl = SetOrchUrlBox.Text.Trim();
        _settings.OrchestratorApiKey = SetOrchApiKeyBox.Text.Trim();
        _settings.PlaylistChannelCode = string.IsNullOrWhiteSpace(SetPlaylistChannelBox.Text)
            ? "Semerkand_HD" : SetPlaylistChannelBox.Text.Trim();
        _settings.ControllerDeviceId = string.IsNullOrWhiteSpace(SetCtrlDeviceIdBox.Text)
            ? $"mcr-ctrl-{Environment.MachineName.ToLowerInvariant()}" : SetCtrlDeviceIdBox.Text.Trim();
        _settings.PlaylistShareRoot = SetPlaylistShareBox.Text.Trim();
        _settings.SmbUsername = SetSmbUserBox.Text.Trim();
        if (!string.IsNullOrEmpty(SetSmbPassBox.Password))
            _settings.SetSmbPassword(SetSmbPassBox.Password);
        _settings.Save();

        _orch?.UpdateSettings(_settings);
        DailySyncChannelCombo.Text = _settings.PlaylistChannelCode;
        SetOrchStatusText.Text = "Kaydedildi, bağlantılar test ediliyor...";
        await RunAllSystemChecksAsync();
    }

    // =========================================================================
    // DAILY PLAYLIST AUTO-LOAD, 206 VERIFY, 202 TRANSFER & DIFF TRACKING
    // =========================================================================

    private void DailyDateTodayBtn_Click(object sender, RoutedEventArgs e) => DailySyncDatePicker.SelectedDate = DateTime.Today;
    private void DailyDateTomorrowBtn_Click(object sender, RoutedEventArgs e) => DailySyncDatePicker.SelectedDate = DateTime.Today.AddDays(1);

    private async void DailyFetchAndCheckBtn_Click(object sender, RoutedEventArgs e)
    {
        DateTime targetDate = DailySyncDatePicker.SelectedDate ?? DateTime.Today;
        string channel = string.IsNullOrWhiteSpace(DailySyncChannelCombo.Text)
            ? _settings.PlaylistChannelCode
            : DailySyncChannelCombo.Text.Trim();

        DailySyncSummaryText.Text = $"Liste okunuyor ({targetDate:yyyy-MM-dd} / {channel})...";
        DailySyncDiffBanner.Visibility = Visibility.Collapsed;

        // 1. Ensure SMB connection (using merkez\tv.admin if configured)
        var (smbOk, smbMsg) = await Task.Run(() =>
            NetworkShareHelper.EnsureShareConnected(
                _settings.PlaylistShareRoot, _settings.SmbUsername, _settings.GetSmbPassword()));
        if (!smbOk)
        {
            DailySyncSummaryText.Text = smbMsg;
            MessageBox.Show(smbMsg + "\n\nAyarlar penceresinden SMB paylaşım yolunu veya kullanıcı/şifreyi düzenleyebilirsiniz.",
                "Paylaşım Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 2. Parse manifest.json (or .lpl fallback)
        var knownLogos = _logoFiles.Select(l => l.FileName).ToList();
        var loaded = await Task.Run(() =>
            DailyManifestLoader.LoadFromShare(_settings.PlaylistShareRoot, targetDate, channel, knownLogos));

        if (!loaded.Ok)
        {
            DailySyncSummaryText.Text = loaded.Error;
            MessageBox.Show(loaded.Error, "Günlük Liste Bulunamadı", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _currentManifest = loaded;
        _dailyAllRows = loaded.Items;

        // 3. Check physical existence on 206 Engine (fast clips.check_batch OR fallback clips.list)
        await CheckDailyRowsAgainstEngineAsync();

        // 4. Sync manifest to Orchestrator 82 (tracks version history & manifest diffs!)
        if (_orch != null && _orch.IsConfigured)
        {
            var syncRes = await _orch.SyncPlaylistAsync(loaded);
            if (syncRes.Ok)
            {
                _currentOrchestratorPlaylistId = syncRes.PlaylistId;
                if (syncRes.Changed && (syncRes.AddedFiles.Count > 0 || syncRes.RemovedFiles.Count > 0))
                {
                    DailySyncDiffBanner.Visibility = Visibility.Visible;
                    DailySyncDiffText.Text =
                        $"⚠ Liste güncellendi (v{syncRes.VersionNo}): +{syncRes.AddedFiles.Count} yeni dosya / -{syncRes.RemovedFiles.Count} çıkarılan dosya.";
                }
            }
            else
            {
                DailyHealthDetailsText.Text = $"Orchestrator sync uyarısı: {syncRes.Error}";
            }

            // 5. Merge live transfer statuses from Orchestrator
            await RefreshDailyTransferStatusesAsync();
        }

        ApplyDailySyncFilterAndSummary();
        _ctrlLog.Info("DailySync",
            $"Günlük liste yüklendi: {loaded.BroadcastDate} {loaded.ChannelCode} ({loaded.ManifestFileName}, {loaded.Items.Count} satır)");
    }

    private async Task CheckDailyRowsAgainstEngineAsync()
    {
        if (!_rpc.IsConnected || _dailyAllRows.Count == 0)
        {
            foreach (var r in _dailyAllRows) r.Status = "KONTROL";
            return;
        }

        var uniqueNames = _dailyAllRows
            .Select(r => r.TargetFileName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Prefer v1.5.0-sync fast clips.check_batch (<10ms for 100 files!)
        var batchResp = await _rpc.CallAsync("clips.check_batch", new { file_names = uniqueNames, probe_existing = false });
        if (batchResp.Ok && batchResp.Result.TryGetProperty("files", out var filesEl))
        {
            var map = new Dictionary<string, (bool Exists, bool OnAir)>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in filesEl.EnumerateArray())
            {
                string fn = f.TryGetProperty("file_name", out var fnEl) ? (fnEl.GetString() ?? "") : "";
                bool ex = f.TryGetProperty("exists", out var exEl) && exEl.GetBoolean();
                bool oa = f.TryGetProperty("in_use_on_air", out var oaEl) && oaEl.GetBoolean();
                if (!string.IsNullOrEmpty(fn)) map[fn] = (ex, oa);
            }
            foreach (var r in _dailyAllRows)
            {
                if (map.TryGetValue(r.TargetFileName, out var info))
                {
                    r.Status = info.Exists ? "HAZIR" : "EKSİK";
                    r.ProgressText = info.Exists ? (info.OnAir ? "ON-AIR" : "206'da") : "Yok";
                }
                else
                {
                    r.Status = "EKSİK";
                    r.ProgressText = "Yok";
                }
            }
            return;
        }

        // Fallback for v1.4.0 Engine (before v1.5.0-sync upgrade): use clips.list snapshot
        await RefreshLocalClipsAsync(false);
        var existingSet = new HashSet<string>(_allLocalClips.Select(c => c.FileName), StringComparer.OrdinalIgnoreCase);
        foreach (var r in _dailyAllRows)
        {
            bool ex = existingSet.Contains(r.TargetFileName);
            r.Status = ex ? "HAZIR" : "EKSİK";
            r.ProgressText = ex ? "206'da" : "Yok";
        }
    }

    private async void DailyEnqueueMissingBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentManifest == null || _dailyAllRows.Count == 0)
        {
            MessageBox.Show("Önce 'Listeyi Çek & Kontrol Et' ile günlük listeyi yükleyin.", "Bilgi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_orch == null || !_orch.IsConfigured)
        {
            MessageBox.Show("Orchestrator API anahtarı (CONTROLLER_API_KEY) ayarlı değil. Ayarlar'dan girin.", "Ayar Gerekli", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var missingRows = _dailyAllRows
            .Where(r => r.Status is "EKSİK" or "HATA")
            .ToList();

        if (missingRows.Count == 0)
        {
            MessageBox.Show("Listedeki tüm klipler 206 üzerinde zaten HAZIR durumda!", "Eksik Dosya Yok", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var (ok, msg, jobs) = await _orch.EnqueueTransfersAsync(
            _currentOrchestratorPlaylistId,
            _currentManifest.BroadcastDate,
            _currentManifest.ChannelCode,
            missingRows,
            force: false);

        if (!ok)
        {
            MessageBox.Show(msg, "Transfer Kuyruk Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _ctrlLog.Info("Transfer", msg);
        DailySyncSummaryText.Text = msg;
        await RefreshDailyTransferStatusesAsync();
    }

    private async void DailyRefreshTransfersBtn_Click(object sender, RoutedEventArgs e)
    {
        await CheckDailyRowsAgainstEngineAsync();
        await RefreshDailyTransferStatusesAsync();
    }

    private async Task RefreshDailyTransferStatusesAsync()
    {
        if (_orch == null || !_orch.IsConfigured || _currentManifest == null || _dailyAllRows.Count == 0) return;
        if (_dailySyncPollBusy) return;
        _dailySyncPollBusy = true;
        try
        {
            var jobs = await _orch.GetTransfersAsync(_currentManifest.BroadcastDate, _currentManifest.ChannelCode);
            var latestByFile = new Dictionary<string, OrchestratorTransferJobDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var j in jobs)
            {
                if (!latestByFile.TryGetValue(j.TargetFileName, out var cur) || j.Id > cur.Id)
                    latestByFile[j.TargetFileName] = j;
            }

            foreach (var row in _dailyAllRows)
            {
                if (!latestByFile.TryGetValue(row.TargetFileName, out var job)) continue;
                row.ActiveJobId = job.Id;
                row.ErrorText = job.LastError;

                switch (job.Status)
                {
                    case "COMPLETED":
                    case "ALREADY_EXISTS":
                        row.Status = "HAZIR";
                        row.ProgressText = "100% ✓";
                        row.ErrorText = "";
                        break;
                    case "COPYING":
                        row.Status = "AKTARILIYOR";
                        row.ProgressText = $"{job.ProgressPct:F0}% ({job.SpeedMbps:F0}MB/s)";
                        break;
                    case "VERIFYING":
                        row.Status = "DOĞRULANIYOR";
                        row.ProgressText = "SHA/Probe...";
                        break;
                    case "QUEUED":
                    case "CLAIMED":
                        row.Status = "KUYRUKTA";
                        row.ProgressText = job.Status == "CLAIMED" ? "Başlıyor..." : "Sırada";
                        break;
                    case "DEFERRED_ON_AIR":
                        row.Status = "ON-AIR BEKLEME";
                        row.ProgressText = "60s erteleme";
                        break;
                    case "FAILED_RETRY":
                        row.Status = "HATA";
                        row.ProgressText = $"Tekrar {job.AttemptCount}/{job.MaxAttempts}";
                        break;
                    case "DEAD_LETTER":
                        row.Status = "HATA";
                        row.ProgressText = $"BAŞARISIZ ({job.AttemptCount}/{job.MaxAttempts})";
                        break;
                }
            }

            ApplyDailySyncFilterAndSummary();
        }
        finally
        {
            _dailySyncPollBusy = false;
        }
    }

    private void DailyFilterChanged(object sender, RoutedEventArgs e) => ApplyDailySyncFilterAndSummary();

    private void ApplyDailySyncFilterAndSummary()
    {
        bool onlyIssues = DailyFilterIssuesCheck.IsChecked == true;
        _dailyVisibleRows.Clear();
        foreach (var r in _dailyAllRows)
        {
            if (!onlyIssues || r.Status != "HAZIR")
                _dailyVisibleRows.Add(r);
        }

        int totalRows = _dailyAllRows.Count;
        int uniqueCount = _dailyAllRows.Select(r => r.TargetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int readyCount = _dailyAllRows.Count(r => r.Status == "HAZIR");
        int missingCount = _dailyAllRows.Count(r => r.Status == "EKSİK");
        int activeCount = _dailyAllRows.Count(r => r.Status is "AKTARILIYOR" or "DOĞRULANIYOR" or "KUYRUKTA");
        int errCount = _dailyAllRows.Count(r => r.Status is "HATA" or "ON-AIR BEKLEME");

        DailySyncSummaryText.Text =
            $"{totalRows} satır ({uniqueCount} klip) | ✅ {readyCount} | ❌ {missingCount} | ⏳ {activeCount} | ⚠ {errCount}";
        UpdateDailySyncRailDot(missingCount > 0 || errCount > 0);
    }

    private async void DailyLoadToEngineBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("206 Playout Engine bağlı değil!", "Bağlantı Yok", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_dailyAllRows.Count == 0)
        {
            MessageBox.Show("Önce günlük listeyi çekin.", "Liste Boş", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int missing = _dailyAllRows.Count(r => r.Status != "HAZIR");
        string ask = missing > 0
            ? $"Mevcut 206 yayın listesi temizlenip {_dailyAllRows.Count} satır yüklenecek.\n\nNOT: {missing} satırın dosyası henüz aktarılmamış (listede kırmızı EKSİK işaretiyle yer alacak, 202 kopyaladıkça otomatik HAZIR olacak).\n\nDevam edilsin mi?"
            : $"Mevcut 206 yayın listesi temizlenip {_dailyAllRows.Count} satır yüklenecek. Devam edilsin mi?";
        if (MessageBox.Show(ask, "206 Playout Listesine Yükle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await _rpc.CallAsync("playlist.clear");
        int added = 0;
        foreach (var row in _dailyAllRows)
        {
            string fullPath = Path.Combine(_serverClipsDir, row.TargetFileName);
            string logo = !string.IsNullOrWhiteSpace(row.ResolvedLogoFile)
                ? row.ResolvedLogoFile
                : LiberoMamService.SuggestLogoForItem(row.Title, row.Category, _settings.AutoAssignLogoByCategory);

            var r = await _rpc.CallAsync("playlist.add_clip", new
            {
                path = fullPath,
                title = row.Title,
                logo_file = logo,
                category = row.Category,
                loop = false,
                allow_missing = true,
                expected_duration_frames = (long)row.DurationSec * 25L
            });
            if (r.Ok) added++;
        }

        await _rpc.CallAsync("playlist.verify_files");
        await RefreshPlaylistAsync();
        _ctrlLog.Info("DailySync", $"206 Playout listesine {added}/{_dailyAllRows.Count} satır yüklendi.");
        MessageBox.Show($"206 Playout listesine {added} satır başarıyla yüklendi!", "Tamamlandı", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // =========================================================================
    // ERROR ROW INLINE EDITOR & TRANSFER RECOVERY (EDIT / RETRY / CANCEL)
    // =========================================================================

    private void DailySyncGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row) return;
        DailyEditHeaderText.Text = $"SATIR #{row.OrderNo} ({row.StartTime}) — {row.Title}";
        DailyEditErrorText.Text = string.IsNullOrWhiteSpace(row.ErrorText)
            ? $"Durum: {row.Status} {(row.ActiveJobId.HasValue ? $"(İş #{row.ActiveJobId})" : "")}"
            : $"HATA (İş #{row.ActiveJobId}): {row.ErrorText}";
        DailyEditErrorText.Foreground = string.IsNullOrWhiteSpace(row.ErrorText) ? Brushes.LightSkyBlue : Brushes.Salmon;
        DailyEditFileNameBox.Text = row.TargetFileName;
        DailyEditMamIdBox.Text = row.MamFileId?.ToString() ?? "";
        DailyEditSourcePathBox.Text = row.SmbHighResPath;
        DailyEditLogoBox.Text = row.ResolvedLogoFile;
    }

    private async void DailyEditResendBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row || _currentManifest == null) return;
        if (_orch == null || !_orch.IsConfigured)
        {
            MessageBox.Show("Orchestrator API anahtarı ayarlı değil.", "Uyarı", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string newFn = DailyEditFileNameBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(newFn))
        {
            row.TargetFileName = newFn.Contains('.') ? newFn : newFn + ".mxf";
            row.LplFileId = Path.GetFileNameWithoutExtension(row.TargetFileName);
        }
        row.MamFileId = int.TryParse(DailyEditMamIdBox.Text.Trim(), out int mid) && mid > 0 ? mid : null;
        row.SmbHighResPath = DailyManifestLoader.RewriteArchiveIp(DailyEditSourcePathBox.Text.Trim());
        row.ResolvedLogoFile = DailyEditLogoBox.Text.Trim();

        // Cancel old stuck/failed job if exists, then force-enqueue edited row
        if (row.ActiveJobId.HasValue && row.Status is "HATA" or "KUYRUKTA" or "ON-AIR BEKLEME")
        {
            await _orch.CancelTransferAsync(row.ActiveJobId.Value);
        }

        var (ok, msg, _) = await _orch.EnqueueTransfersAsync(
            _currentOrchestratorPlaylistId,
            _currentManifest.BroadcastDate,
            _currentManifest.ChannelCode,
            new[] { row },
            force: true);

        DailyEditErrorText.Text = msg;
        DailyEditErrorText.Foreground = ok ? Brushes.LightGreen : Brushes.Salmon;
        _ctrlLog.Info("DailySync", $"Satır #{row.OrderNo} düzenlenip 202'ye gönderildi: {row.TargetFileName} -> {msg}");
        await RefreshDailyTransferStatusesAsync();
    }

    private async void DailyRetrySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row || !row.ActiveJobId.HasValue || _orch == null) return;
        var (ok, msg) = await _orch.RetryTransferAsync(row.ActiveJobId.Value);
        DailyEditErrorText.Text = msg;
        DailyEditErrorText.Foreground = ok ? Brushes.LightGreen : Brushes.Salmon;
        await RefreshDailyTransferStatusesAsync();
    }

    private async void DailyCancelSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row || !row.ActiveJobId.HasValue || _orch == null) return;
        var (ok, msg) = await _orch.CancelTransferAsync(row.ActiveJobId.Value);
        DailyEditErrorText.Text = msg;
        DailyEditErrorText.Foreground = ok ? Brushes.Khaki : Brushes.Salmon;
        await RefreshDailyTransferStatusesAsync();
    }
}
