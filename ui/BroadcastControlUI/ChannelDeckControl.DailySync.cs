using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class ChannelDeckControl
{
    private OrchestratorApiService? _orch;
    private readonly ObservableCollection<DailySyncRow> _dailyVisibleRows = new();
    private List<DailySyncRow> _dailyAllRows = new();
    private DailyManifestLoadResult? _currentManifest;
    private long? _currentOrchestratorPlaylistId;
    private string _lastAddedManifestKey = "";
    private bool _dailySyncPollBusy;
    private bool _dailyFetchBusy;
    private bool _transferEnqueueBusy;

    private static readonly CultureInfo TrCulture = CultureInfo.GetCultureInfo("tr-TR");

    private void InitializeDailySyncFeature()
    {
        _orch = new OrchestratorApiService(_settings);
        DailySyncGrid.ItemsSource = _dailyVisibleRows;
        DailySyncDatePicker.SelectedDate = DateTime.Today;
        UpdateDailyDateLabel();
        DailySyncChannelCombo.Text = string.IsNullOrWhiteSpace(_settings.PlaylistChannelCode)
            ? "Semerkand_HD"
            : _settings.PlaylistChannelCode;
        UpdateDailyActionButtonsState();
    }

    private void UpdateDailyDateLabel()
    {
        DateTime dt = DailySyncDatePicker.SelectedDate ?? DateTime.Today;
        DailySelectedDateLabel.Text = dt.ToString("dd.MM.yyyy dddd", TrCulture);
    }

    private void DailySyncDatePicker_SelectedDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateDailyDateLabel();
        UpdateDailyActionButtonsState();
    }

    private void DailyDatePrevBtn_Click(object sender, RoutedEventArgs e)
    {
        DailySyncDatePicker.SelectedDate = (DailySyncDatePicker.SelectedDate ?? DateTime.Today).AddDays(-1);
    }

    private void DailyDateNextBtn_Click(object sender, RoutedEventArgs e)
    {
        DailySyncDatePicker.SelectedDate = (DailySyncDatePicker.SelectedDate ?? DateTime.Today).AddDays(1);
    }

    private void DailyDateTodayBtn_Click(object sender, RoutedEventArgs e) => DailySyncDatePicker.SelectedDate = DateTime.Today;
    private void DailyDateTomorrowBtn_Click(object sender, RoutedEventArgs e) => DailySyncDatePicker.SelectedDate = DateTime.Today.AddDays(1);

    private readonly Dictionary<string, DailySyncRow> _manifestClipIndex = new(StringComparer.OrdinalIgnoreCase);

    private void RebuildManifestClipIndex(IEnumerable<DailySyncRow> rows)
    {
        _manifestClipIndex.Clear();
        foreach (var r in rows)
        {
            if (!string.IsNullOrWhiteSpace(r.LplFileId))
                _manifestClipIndex[r.LplFileId.Trim()] = r;
            if (!string.IsNullOrWhiteSpace(r.TargetFileName))
            {
                _manifestClipIndex[r.TargetFileName.Trim()] = r;
                string noExt = Path.GetFileNameWithoutExtension(r.TargetFileName.Trim());
                if (!string.IsNullOrWhiteSpace(noExt)) _manifestClipIndex[noExt] = r;
            }
            if (!string.IsNullOrWhiteSpace(r.PhysicalFileName))
            {
                _manifestClipIndex[r.PhysicalFileName.Trim()] = r;
                string noExt = Path.GetFileNameWithoutExtension(r.PhysicalFileName.Trim());
                if (!string.IsNullOrWhiteSpace(noExt)) _manifestClipIndex[noExt] = r;
            }
        }
    }

    private DailySyncRow? FindManifestMetadataForItem(PlaylistItemDto it)
    {
        if (it == null) return null;
        string fn = Path.GetFileName(it.FilePath ?? "");
        string noExt = Path.GetFileNameWithoutExtension(fn);

        if (!string.IsNullOrWhiteSpace(fn) && _manifestClipIndex.TryGetValue(fn, out var r1)) return r1;
        if (!string.IsNullOrWhiteSpace(noExt) && _manifestClipIndex.TryGetValue(noExt, out var r2)) return r2;
        if (!string.IsNullOrWhiteSpace(it.FileIdText) && _manifestClipIndex.TryGetValue(it.FileIdText, out var r3)) return r3;
        if (!string.IsNullOrWhiteSpace(it.Title) && _manifestClipIndex.TryGetValue(it.Title, out var r4)) return r4;
        return null;
    }

    private async Task PreloadLatestManifestMetadataInBackgroundAsync()
    {
        try
        {
            var res = await Task.Run(() =>
            {
                NetworkShareHelper.EnsureShareConnected(
                    _settings.PlaylistShareRoot, _settings.SmbUsername, _settings.GetSmbPassword());
                return DailyManifestLoader.LoadLatestAvailableForChannel(
                    _settings.PlaylistShareRoot, _settings.PlaylistChannelCode, null);
            });

            if (res != null && res.Ok && res.Items.Count > 0)
            {
                RebuildManifestClipIndex(res.Items);
                string csvInfo = string.IsNullOrEmpty(res.CsvFileName) ? "" : $" + {res.CsvFileName}";
                _ctrlLog.Info("DailySync",
                    $"Manifest/CSV detay önbelleği yüklendi ({res.BroadcastDate}: {res.ManifestFileName}{csvInfo}, {res.Items.Count} satır)");
            }
        }
        catch { }
    }

    private void OnEnginePlaylistCleared()
    {
        _lastAddedManifestKey = "";
        UpdateDailyActionButtonsState();
    }

    private void ApplyOrchestratorSettingsToUi()
    {
        SetOrchUrlBox.Text = _settings.OrchestratorUrl;
        SetOrchApiKeyBox.Text = _settings.OrchestratorApiKey;
        SetPlaylistChannelBox.Text = _settings.PlaylistChannelCode;
        SetCtrlDeviceIdBox.Text = _settings.ControllerDeviceId;
        SetPlaylistShareBox.Text = _settings.PlaylistShareRoot;
        SetArchiveShareBox.Text = _settings.ArchiveShareRoot;
        SetClipsShareBox.Text = _settings.MamShareRoot;
        SetSmbUserBox.Text = _settings.SmbUsername;
        SetSmbPassBox.Text = _settings.GetSmbPassword();
    }

    // =========================================================================
    // TURKISH ERROR TRANSLATION (CLEAR BROADCAST OPERATOR MESSAGES)
    // =========================================================================

    private static string TranslateErrorToTurkish(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string low = raw.ToLowerInvariant();

        if (low.Contains("source file not found"))
        {
            int idx = raw.IndexOf("Checked:", StringComparison.OrdinalIgnoreCase);
            string checkedPart = idx >= 0 ? "\nKontrol edilen yollar: " + raw.Substring(idx + 8).Trim() : "";
            return "Dosya kaynak depolarda (MAM HighRes / Yayın Arşivi) bulunamadı. Aşağıdan dosya adını veya kaynak yolunu kontrol edip düzeltebilirsiniz." + checkedPart;
        }
        if (low.Contains("lease lost") || low.Contains("lease expired"))
            return "Transfer zaman aşımına uğradı veya iş iptal edildi (sistem otomatik tekrar deneyecek).";
        if (low.Contains("on-air") || low.Contains("cued"))
            return "Dosya şu an 206'da yayında (ON-AIR) veya sıradaki klip (CUED) — yayın güvenliği için 60 sn ertelendi.";
        if (low.Contains("disk_space_low") || low.Contains("disk free space"))
            return "KRİTİK: 206 diskinde boş alan 50 GB altına düştü — transfer güvenlik amacıyla durduruldu!";
        if (low.Contains("destination share unreachable"))
            return "206 hedef paylaşımına (ClipsSemTV) erişilemedi. 202 sunucusundaki bağlantı ayarlarını kontrol edin.";
        if (low.Contains("integrity verification failed"))
            return "Kopyalanan dosya bütünlük kontrolünden (boyut / SHA-256) geçemedi — otomatik yeniden deneniyor.";
        if (low.Contains("ffmpeg probe rejected"))
            return "206 motoru aktarılan dosyayı bozuk veya okunamaz olarak reddetti.";
        if (low.Contains("transfer exception:"))
            return "Transfer sırasında ağ veya dosya erişim hatası: " + raw.Substring(raw.IndexOf(':') + 1).Trim();

        return raw;
    }

    // =========================================================================
    // AUTOMATIC STARTUP & ENGINE-CONNECT HEALTH CHECKS (5 NODES)
    // =========================================================================

    private async Task RunAllSystemChecksAsync()
    {
        var details = new List<string>();
        bool anyIssue = false;

        // 1. Playout Engine check
        bool engOk = _rpc.IsConnected;
        string engTxt = engOk ? "Motor: ✓" : "Motor: ✖";
        if (engOk)
        {
            var verifyResp = await _rpc.CallAsync("playlist.verify_files");
            if (verifyResp.Ok && verifyResp.Result.TryGetProperty("missing_count", out var mcEl))
            {
                int miss = mcEl.GetInt32();
                if (miss > 0)
                {
                    engTxt = $"Motor: {miss} Eksik";
                    details.Add($"Yayın akışında {miss} eksik dosya bulunuyor.");
                    anyIssue = true;
                }
            }
        }
        else
        {
            details.Add($"Yayın Motoru ({_settings.EngineHost}:{_settings.EnginePort}) erişilemedi.");
            anyIssue = true;
        }
        SetHealthBadge(BadgeCheckEngine, TxtCheckEngine, engTxt, engOk && !engTxt.Contains("Eksik"), engOk && engTxt.Contains("Eksik"));

        // 2. Merkez API & Transfer Servisi check
        bool orchOk = false;
        bool xferOk = false;
        bool xferDegraded = false;
        string xferBadgeText = "Transfer Servisi: --";

        if (_orch != null)
        {
            var (ok, msg, devices) = await _orch.CheckHealthAndDevicesAsync();
            orchOk = ok;
            TopOrchBadge.Text = ok ? "MERKEZ: BAĞLI" : "MERKEZ: HATA";
            TopOrchBadge.Foreground = ok ? ThemeOkBrush : ThemeErrBrush;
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
                    string trStatus = xferOk ? "Aktif" : (xferDegraded ? "Uyarılı" : "Çevrimdışı");
                    xferBadgeText = $"Transfer Servisi: {trStatus}";
                    TopTransfer202Badge.Text = $"TRANSFER: {trStatus.ToUpper(TrCulture)}";
                    TopTransfer202Badge.Foreground = xferOk ? ThemeOkBrush : (xferDegraded ? ThemeWarnBrush : ThemeErrBrush);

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
                                details.Add($"Transfer Servisi [{cname}]: {cdet}");
                                anyIssue = true;
                            }
                        }
                    }

                    if (!xferOk && !xferDegraded)
                    {
                        details.Add("Transfer Servisi çevrimdışı (çalışmıyor).");
                        anyIssue = true;
                    }
                }
                else
                {
                    xferBadgeText = "Transfer Servisi: Kayıt Yok";
                    TopTransfer202Badge.Text = "TRANSFER: KAYIT YOK";
                    TopTransfer202Badge.Foreground = ThemeWarnBrush;
                    anyIssue = true;
                }
            }
        }
        SetHealthBadge(BadgeCheckOrch, TxtCheckOrch, orchOk ? "Merkez: ✓" : "Merkez: ✖", orchOk, false);
        SetHealthBadge(BadgeCheck202, TxtCheck202, xferOk ? "Transfer: ✓" : (xferDegraded ? "Transfer: ⚠" : "Transfer: ✖"), xferOk, xferDegraded);

        // 3. Libero MAM SQL check
        var (mamOk, mamMsg, _) = await _mam.TestConnectionAsync();
        SetHealthBadge(BadgeCheckMam, TxtCheckMam, mamOk ? "MAM: ✓" : "MAM: ✖", mamOk, false);
        if (!mamOk) { details.Add(mamMsg); anyIssue = true; }

        // 4. Playlist SMB share check
        var (smbOk, smbMsg) = await Task.Run(() =>
            NetworkShareHelper.EnsureShareConnected(
                _settings.PlaylistShareRoot, _settings.SmbUsername, _settings.GetSmbPassword()));
        SetHealthBadge(BadgeCheckSmb, TxtCheckSmb, smbOk ? "Liste: ✓" : "Liste: ✖", smbOk, false);
        if (!smbOk) { details.Add(smbMsg); anyIssue = true; }

        DailyHealthDetailsText.Text = details.Count == 0
            ? ""
            : string.Join(Environment.NewLine, details.Take(4));
        DailyHealthDetailsText.Visibility = details.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _lastHealthAnyIssue = anyIssue;
        DailyHealthDetailsText.Foreground = anyIssue ? ThemeWarnBrush : ThemeOkBrush;

        UpdateDailySyncRailDot(anyIssue);
        string hcMsg = anyIssue
            ? $"Sistem kontrolü uyarılarla tamamlandı: {string.Join(" | ", details)}"
            : "Tüm sistem kontrolleri (206, 82, 202, 254 MAM, 70 SMB) başarılı.";
        _ctrlLog.Info("HealthCheck", hcMsg);
        if (_orch != null && _orch.IsConfigured)
            _ = _orch.PostSystemEventAsync(anyIssue ? "WARN" : "INFO", "CONTROLLER", "HEALTH_CHECK", hcMsg);
    }

    private readonly Dictionary<Border, (TextBlock Txt, bool Ok, bool Warn)> _healthBadgeStates = new();
    private bool _lastHealthAnyIssue;

    private void SetHealthBadge(Border badge, TextBlock txt, string text, bool ok, bool warn)
    {
        txt.Text = text;
        _healthBadgeStates[badge] = (txt, ok, warn);
        ApplyHealthBadgeStyle(badge, txt, ok, warn);
    }

    private void ApplyHealthBadgeStyle(Border badge, TextBlock txt, bool ok, bool warn)
    {
        bool light = IsLightTheme;
        if (ok)
        {
            badge.Background = light ? new SolidColorBrush(Color.FromRgb(220, 252, 231)) : new SolidColorBrush(Color.FromRgb(25, 66, 38));
            txt.Foreground = light ? new SolidColorBrush(Color.FromRgb(21, 128, 61)) : Brushes.LightGreen;
        }
        else if (warn)
        {
            badge.Background = light ? new SolidColorBrush(Color.FromRgb(254, 243, 199)) : new SolidColorBrush(Color.FromRgb(74, 52, 16));
            txt.Foreground = light ? new SolidColorBrush(Color.FromRgb(180, 83, 9)) : Brushes.Khaki;
        }
        else
        {
            badge.Background = light ? new SolidColorBrush(Color.FromRgb(254, 226, 226)) : new SolidColorBrush(Color.FromRgb(78, 24, 24));
            txt.Foreground = light ? new SolidColorBrush(Color.FromRgb(185, 28, 28)) : Brushes.LightCoral;
        }
    }

    private void ReapplyHealthBadgeThemes()
    {
        foreach (var kv in _healthBadgeStates)
            ApplyHealthBadgeStyle(kv.Key, kv.Value.Txt, kv.Value.Ok, kv.Value.Warn);
        if (_healthBadgeStates.Count > 0)
            DailyHealthDetailsText.Foreground = _lastHealthAnyIssue ? ThemeWarnBrush : ThemeOkBrush;
    }

    private void UpdateDailySyncRailDot(bool hasWarningOrError)
    {
        int dailyIssueCount = _dailyAllRows.Count(r => r.Status is "EKSİK" or "HATA" or "ON-AIR BEKLEME");
        bool activeDailyTransfer = _dailyAllRows.Any(r => r.Status is "AKTARILIYOR" or "DOĞRULANIYOR" or "KUYRUKTA");

        Brush brush = activeDailyTransfer
            ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
            : (hasWarningOrError || dailyIssueCount > 0)
                ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                : new SolidColorBrush(Color.FromRgb(0, 230, 118));

        DotRailDailySync.Background = brush;
        DotRailDailySync.BorderBrush = (activeDailyTransfer || dailyIssueCount > 0) ? Brushes.White : new SolidColorBrush(Color.FromRgb(15, 23, 42));
        WinDailySyncDot.Background = brush;

        if (dailyIssueCount > 0)
        {
            RailDailyWarnBadge.Visibility = Visibility.Visible;
            RailDailyWarnText.Text = dailyIssueCount > 99 ? "99+" : dailyIssueCount.ToString();
            DotRailDailySync.Visibility = Visibility.Collapsed;
        }
        else
        {
            RailDailyWarnBadge.Visibility = Visibility.Collapsed;
            DotRailDailySync.Visibility = Visibility.Visible;
        }
    }

    private void UpdateDailySyncRailBadge(bool anyTransferRunning, int transferErrCount)
    {
        bool hasDailyWarn = _dailyAllRows.Any(r => r.Status is "EKSİK" or "HATA" or "ON-AIR BEKLEME");
        UpdateDailySyncRailDot(hasDailyWarn);
    }

    private async void RunStartupHealthChecksBtn_Click(object sender, RoutedEventArgs e)
    {
        DailyHealthDetailsText.Text = "Tüm bağlantılar kontrol ediliyor...";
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
        _settings.ArchiveShareRoot = SetArchiveShareBox.Text.Trim();
        _settings.MamShareRoot = SetClipsShareBox.Text.Trim();
        _settings.SmbUsername = SetSmbUserBox.Text.Trim();
        _settings.SetSmbPassword(SetSmbPassBox.Text);
        _settings.Save();

        _orch?.UpdateSettings(_settings);
        DailySyncChannelCombo.Text = _settings.PlaylistChannelCode;
        SetOrchStatusText.Text = "Kaydedildi, bağlantılar test ediliyor...";
        await RunAllSystemChecksAsync();
    }

    // =========================================================================
    // DAILY PLAYLIST AUTO-LOAD, 206 VERIFY, 202 TRANSFER & SMART BUTTON STATES
    // =========================================================================

    private string CurrentManifestKey =>
        _currentManifest == null ? "" : $"{_currentManifest.BroadcastDate}|{_currentManifest.ChannelCode}|{_currentManifest.ManifestSha256}";

    private void UpdateDailyActionButtonsState()
    {
        bool hasList = _currentManifest != null && _dailyAllRows.Count > 0;
        int missingOrErrCount = _dailyAllRows.Count(r => r.Status is "EKSİK" or "HATA");

        // "Eksikleri Transfer Et" becomes disabled when no list is loaded OR zero missing/error items remain!
        DailyTransferMissingBtn.IsEnabled = hasList && missingOrErrCount > 0;
        DailyTransferMissingBtn.Content = !hasList
            ? "🚀 Eksikleri Transfer Et"
            : (missingOrErrCount > 0 ? $"🚀 Eksikleri Transfer Et ({missingOrErrCount})" : "✓ Eksik Dosya Yok");
        DailyTransferMissingBtn.Opacity = DailyTransferMissingBtn.IsEnabled ? 1.0 : 0.45;

        // "Listeyi Ekle" becomes disabled if this exact day/channel/manifest was already added to 206!
        bool alreadyAddedSameDay = hasList &&
                                   !string.IsNullOrEmpty(_lastAddedManifestKey) &&
                                   _lastAddedManifestKey == CurrentManifestKey &&
                                   _playlist.Count > 0;
        DailyAddListBtn.IsEnabled = hasList && !alreadyAddedSameDay;
        DailyAddListBtn.Content = alreadyAddedSameDay ? "✓ Liste Eklendi" : "➕ Listeyi Ekle";
        DailyAddListBtn.Opacity = DailyAddListBtn.IsEnabled ? 1.0 : 0.45;
    }

    private async void DailyFetchAndCheckBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_dailyFetchBusy || _bulkPlaylistLoading) return;
        _dailyFetchBusy = true;
        try
        {
            DateTime targetDate = DailySyncDatePicker.SelectedDate ?? DateTime.Today;
            string channel = string.IsNullOrWhiteSpace(DailySyncChannelCombo.Text)
                ? _settings.PlaylistChannelCode
                : DailySyncChannelCombo.Text.Trim();

            DailySyncSummaryText.Text = $"⏳ Liste okunuyor ({targetDate:dd.MM.yyyy} / {channel})...";
            DailySyncDiffBanner.Visibility = Visibility.Collapsed;

            // 1. Ensure SMB connection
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
            RebuildManifestClipIndex(loaded.Items);

            // 3. Check physical existence on 206 Engine
            await CheckDailyRowsAgainstEngineAsync();

            // 4. Sync manifest to Orchestrator (tracks version history & manifest diffs!)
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
                    DailyHealthDetailsText.Text = $"Orchestrator senkronizasyon uyarısı: {syncRes.Error}";
                }

                await RefreshDailyTransferStatusesAsync();
            }

            ApplyDailySyncFilterAndSummary();
            string csvInfo = string.IsNullOrEmpty(loaded.CsvFileName) ? "" : $" + {loaded.CsvFileName}";
            _ctrlLog.Info("DailySync",
                $"Günlük liste yüklendi: {loaded.BroadcastDate} {loaded.ChannelCode} ({loaded.ManifestFileName}{csvInfo}, {loaded.Items.Count} satır)");
        }
        finally
        {
            _dailyFetchBusy = false;
        }
    }

    private async void DailyLoadLocalFileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_dailyFetchBusy || _bulkPlaylistLoading) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Bilgisayardan / USB'den Manuel Yayın Listesi Aç (.lpl / .json / .csv)",
            Filter = "Libero & Yayın Listeleri (*.lpl;*.json;*.csv)|*.lpl;*.json;*.csv|Libero LPL (*.lpl)|*.lpl|Tüm Dosyalar (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        _dailyFetchBusy = true;
        try
        {
            string channel = string.IsNullOrWhiteSpace(DailySyncChannelCombo.Text)
                ? _settings.PlaylistChannelCode
                : DailySyncChannelCombo.Text.Trim();

            DailySyncSummaryText.Text = $"⏳ Manuel dosya okunuyor ({Path.GetFileName(dlg.FileName)})...";
            DailySyncDiffBanner.Visibility = Visibility.Collapsed;

            var knownLogos = _logoFiles.Select(l => l.FileName).ToList();
            var loaded = await Task.Run(() =>
                DailyManifestLoader.LoadFromLocalFile(dlg.FileName, channel, knownLogos));

            if (!loaded.Ok || loaded.Items.Count == 0)
            {
                string err = string.IsNullOrWhiteSpace(loaded.Error) ? "Dosyada geçerli yayın satırı bulunamadı." : loaded.Error;
                DailySyncSummaryText.Text = err;
                MessageBox.Show(err, "Manuel Liste Okuma Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _currentManifest = loaded;
            _dailyAllRows = loaded.Items;
            _lastAddedManifestKey = "";
            RebuildManifestClipIndex(loaded.Items);

            // Check physical existence directly on 206 Engine (works even if NAS / Orchestrator are completely offline!)
            await CheckDailyRowsAgainstEngineAsync();

            ApplyDailySyncFilterAndSummary();
            DailySyncDiffBanner.Visibility = Visibility.Visible;
            DailySyncDiffText.Text = $"📂 Manuel dosya yüklendi: {loaded.ManifestFileName} ({loaded.Items.Count} satır) — '➕ Listeyi Ekle' ile doğrudan yayına ekleyebilirsiniz.";
            _ctrlLog.Info("DailySync", $"Manuel liste dosyası açıldı: {loaded.ManifestFileName} ({loaded.Items.Count} satır)");
        }
        finally
        {
            _dailyFetchBusy = false;
        }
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
                if (IsNonTransferableLiveItem(null, r.RowType, r.Title, r.TargetFileName))
                {
                    r.Status = "CANLI";
                    r.ProgressText = "Canlı Yayın";
                    r.ErrorText = "";
                    continue;
                }
                if (map.TryGetValue(r.TargetFileName, out var info))
                {
                    r.Status = info.Exists ? "HAZIR" : "EKSİK";
                    r.ProgressText = info.Exists ? (info.OnAir ? "ON-AIR" : "Sunucuda ✓") : "Yok";
                    if (info.Exists) r.ErrorText = "";
                }
                else
                {
                    r.Status = "EKSİK";
                    r.ProgressText = "Yok";
                }
            }
            return;
        }

        await RefreshLocalClipsAsync(false);
        var existingSet = new HashSet<string>(_allLocalClips.Select(c => c.FileName), StringComparer.OrdinalIgnoreCase);
        foreach (var r in _dailyAllRows)
        {
            if (IsNonTransferableLiveItem(null, r.RowType, r.Title, r.TargetFileName))
            {
                r.Status = "CANLI";
                r.ProgressText = "Canlı Yayın";
                continue;
            }
            bool ex = existingSet.Contains(r.TargetFileName);
            r.Status = ex ? "HAZIR" : "EKSİK";
            r.ProgressText = ex ? "Sunucuda ✓" : "Yok";
        }
    }

    private async void DailyEnqueueMissingBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_transferEnqueueBusy) return;
        if (_currentManifest == null || _dailyAllRows.Count == 0) return;
        if (_orch == null || !_orch.IsConfigured)
        {
            MessageBox.Show("Orchestrator API anahtarı (CONTROLLER_API_KEY) ayarlı değil. Ayarlar'dan girin.", "Ayar Gerekli", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _transferEnqueueBusy = true;
        DailyTransferMissingBtn.IsEnabled = false;
        try
        {
            // Prevent duplicate enqueue of files that are ALREADY queued/copying on this channel!
            var existingJobs = await _orch.GetRecentTransfersAsync(_settings.PlaylistChannelCode, limit: 150);
            var activeFiles = existingJobs
                .Where(j => string.Equals(j.ChannelCode, _settings.PlaylistChannelCode, StringComparison.OrdinalIgnoreCase) &&
                            j.Status is "QUEUED" or "CLAIMED" or "COPYING" or "VERIFYING" or "DEFERRED_ON_AIR")
                .Select(j => j.TargetFileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Strict top-to-bottom order (OrderNo ASC), excluding LIVE/CANLI placeholders & already-active files, deduplicated by filename
            var missingOrdered = _dailyAllRows
                .Where(r => r.Status is "EKSİK" or "HATA")
                .Where(r => !IsNonTransferableLiveItem(null, r.RowType, r.Title, r.TargetFileName))
                .Where(r => !activeFiles.Contains(r.TargetFileName))
                .OrderBy(r => r.OrderNo)
                .GroupBy(r => r.TargetFileName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            if (missingOrdered.Count == 0)
            {
                DailySyncSummaryText.Text = activeFiles.Count > 0
                    ? $"ℹ Eksik dosyalar zaten transfer kuyruğunda ({activeFiles.Count} aktif/sırada)."
                    : "✓ Eksik dosya yok.";
                OpenShellPanelRequested?.Invoke("TRANSFERS");
                TransfersUpdatedByDeck?.Invoke();
                return;
            }

            // Assign strict monotonic priority_air_time (00:00:01, 00:00:02...) so 202 ALWAYS transfers top-to-bottom!
            var queueRows = new List<DailySyncRow>(missingOrdered.Count);
            for (int i = 0; i < missingOrdered.Count; i++)
            {
                var src = missingOrdered[i];
                queueRows.Add(new DailySyncRow
                {
                    OrderNo = i + 1,
                    LplFileId = src.LplFileId,
                    TargetFileName = src.TargetFileName,
                    Title = src.Title,
                    StartTime = TimeSpan.FromSeconds(i + 1).ToString(@"hh\:mm\:ss"),
                    MamFileId = src.MamFileId,
                    SmbHighResPath = src.SmbHighResPath,
                    ExpectedSizeBytes = src.ExpectedSizeBytes
                });
            }

            var (ok, msg, _) = await _orch.EnqueueTransfersAsync(
                _currentOrchestratorPlaylistId,
                _currentManifest.BroadcastDate,
                _settings.PlaylistChannelCode,
                queueRows,
                force: false);

            if (!ok)
            {
                MessageBox.Show(msg, "Transfer Kuyruk Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _ctrlLog.Info("Transfer", msg);
            DailySyncSummaryText.Text = msg;
            await RefreshDailyTransferStatusesAsync();
            OpenShellPanelRequested?.Invoke("TRANSFERS");
            TransfersUpdatedByDeck?.Invoke();
        }
        finally
        {
            _transferEnqueueBusy = false;
            UpdateDailyActionButtonsState();
        }
    }

    private async void DailyRefreshTransfersBtn_Click(object sender, RoutedEventArgs e)
    {
        await CheckDailyRowsAgainstEngineAsync();
        await RefreshDailyTransferStatusesAsync();
        TransfersUpdatedByDeck?.Invoke();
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
                row.ErrorText = TranslateErrorToTurkish(job.LastError);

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
                        row.ProgressText = "Doğrulanıyor";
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
                        row.ProgressText = $"BULUNAMADI ({job.AttemptCount}/{job.MaxAttempts})";
                        break;
                }
            }

            ApplyDailySyncFilterAndSummary();
            // Refresh selected row editor error text live too
            if (DailySyncGrid.SelectedItem is DailySyncRow sel)
                RefreshSelectedRowEditorHeader(sel);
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
            if (!onlyIssues || (r.Status != "HAZIR" && r.Status != "CANLI"))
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
        UpdateDailyActionButtonsState();
    }

    private async void DailyLoadToEngineBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_bulkPlaylistLoading) return;
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("206 Playout Engine bağlı değil!", "Bağlantı Yok", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_dailyAllRows.Count == 0 || _currentManifest == null) return;

        int missing = _dailyAllRows.Count(r => r.Status != "HAZIR");
        string ask = missing > 0
            ? $"{_currentManifest.BroadcastDate} yayın listesi ({_dailyAllRows.Count} satır) akışa eklenecek.\n\nNOT: {missing} satır henüz aktarılmadı (listede kırmızı işaretli görünür, transfer bitince otomatik yeşile döner).\n\nDevam edilsin mi?"
            : $"{_currentManifest.BroadcastDate} yayın listesi ({_dailyAllRows.Count} satır) akışa eklenecek. Devam edilsin mi?";
        if (MessageBox.Show(ask, "Listeyi Ekle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _bulkPlaylistLoading = true;
        DailyAddListBtn.IsEnabled = false;
        DailyAddListBtn.Content = "⏳ Yükleniyor...";
        DailyAddListBtn.Opacity = 0.7;
        ShowPlaylistLoading("Günlük Yayın Listesi Yükleniyor...", $"{_currentManifest.BroadcastDate} ({_currentManifest.ManifestFileName})", 0, _dailyAllRows.Count);

        try
        {
            // Guarantee strict 1..N broadcast order and build batch payload
            var orderedRows = _dailyAllRows.OrderBy(r => r.OrderNo).ToList();

            // Emit logo_file ONLY when logo changes (e.g., entering Reklam or returning to Program).
            // The 206 Engine automatically turns on & keeps the previous logo active when logo_file is "".
            bool hadExistingItems = _playlist.Count > 0;
            string lastEffectiveLogo = "";
            var batchItems = new List<object>(orderedRows.Count);

            foreach (var row in orderedRows)
            {
                string fullPath = Path.Combine(_serverClipsDir, row.TargetFileName);
                string desiredLogo = !string.IsNullOrWhiteSpace(row.ResolvedLogoFile)
                    ? row.ResolvedLogoFile
                    : LiberoMamService.SuggestLogoForItem(row.Title, row.Category, _settings.AutoAssignLogoByCategory);

                if (string.IsNullOrWhiteSpace(desiredLogo) &&
                    !string.Equals(row.RowType, "REKLAM", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(row.Category, "Reklam", StringComparison.OrdinalIgnoreCase))
                {
                    desiredLogo = "Semerkand_Tv_Logo_Corner_HD.mov";
                }

                string emitLogo = "";
                if (!string.IsNullOrWhiteSpace(desiredLogo) &&
                    !string.Equals(desiredLogo, lastEffectiveLogo, StringComparison.OrdinalIgnoreCase))
                {
                    emitLogo = desiredLogo;
                    lastEffectiveLogo = desiredLogo;
                }

                batchItems.Add(new
                {
                    is_live = false,
                    path = fullPath,
                    title = row.Title,
                    in_frame = row.InFrame,
                    out_frame = row.OutFrame,
                    logo_file = emitLogo,
                    category = row.Category,
                    loop = false,
                    allow_missing = true,
                    expected_duration_frames = (long)row.DurationSec * 25L
                });
            }

            DailySyncSummaryText.Text = $"⏳ {batchItems.Count} satır yayın motoruna aktarılıyor (0/{batchItems.Count})...";
            var (batchOk, added, firstAddedItemId, batchErr) = await AddPlaylistItemsChunkedAsync(
                batchItems,
                onProgress: (done, total) =>
                {
                    DailyAddListBtn.Content = $"⏳ {done}/{total}";
                    DailySyncSummaryText.Text = $"⏳ Liste ekleniyor: {done}/{total}...";
                    UpdatePlaylistLoadingProgress(done, total, $"{_currentManifest.BroadcastDate} ({_currentManifest.ManifestFileName})");
                });

            if (!batchOk)
            {
                MessageBox.Show($"Liste eklenirken motor hatası ({added}/{batchItems.Count} eklendi): {batchErr}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
                await RefreshPlaylistAsync(forceRebuild: true);
                return;
            }

            if (hadExistingItems && !string.IsNullOrEmpty(firstAddedItemId) && _orch != null && _orch.IsConfigured)
            {
                try
                {
                    await _orch.RegisterRolloverBoundaryAsync(
                        _currentManifest.ChannelCode,
                        _currentManifest.BroadcastDate,
                        $"{_currentManifest.BroadcastDate} ({_currentManifest.ManifestFileName})",
                        firstAddedItemId,
                        added);
                    _ctrlLog.Info("DailySync", $"Yeni liste sınırı kaydedildi: {_currentManifest.BroadcastDate} (İlk satır: {firstAddedItemId}) — bu liste yayına girince önceki günün BİTTİ satırları otomatik temizlenecek.");
                }
                catch { }
            }

            _lastAddedManifestKey = CurrentManifestKey;
            await _rpc.CallAsync("playlist.verify_files", timeoutMs: 45000);
            await RefreshPlaylistAsync(forceRebuild: true);
            ApplyDailySyncFilterAndSummary();
            _ctrlLog.Info("DailySync", $"Yayın listesine {added}/{orderedRows.Count} satır sırayla eklendi.");
        }
        finally
        {
            _bulkPlaylistLoading = false;
            HidePlaylistLoading();
            UpdateDailyActionButtonsState();
        }
    }

    // =========================================================================
    // ERROR ROW INLINE EDITOR & TRANSFER RECOVERY (EDIT / RETRY / CANCEL)
    // =========================================================================

    private void RefreshSelectedRowEditorHeader(DailySyncRow row)
    {
        DailyEditHeaderText.Text = $"SATIR #{row.OrderNo} ({row.StartTime}) — {row.Title}";
        DailyEditErrorText.Text = string.IsNullOrWhiteSpace(row.ErrorText)
            ? $"Durum: {row.Status} {(row.ActiveJobId.HasValue ? $"(İş #{row.ActiveJobId})" : "")}"
            : $"HATA (İş #{row.ActiveJobId}): {row.ErrorText}";
        DailyEditErrorText.Foreground = string.IsNullOrWhiteSpace(row.ErrorText) ? ThemeInfoBrush : ThemeErrBrush;
    }

    private void DailySyncGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row) return;
        RefreshSelectedRowEditorHeader(row);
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
        DailyEditErrorText.Foreground = ok ? ThemeOkBrush : ThemeErrBrush;
        _ctrlLog.Info("DailySync", $"Satır #{row.OrderNo} düzenlenip tekrar transfer kuyruğuna alındı: {row.TargetFileName} -> {msg}");
        await RefreshDailyTransferStatusesAsync();
        TransfersUpdatedByDeck?.Invoke();
    }

    private async void DailyRetrySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row || !row.ActiveJobId.HasValue || _orch == null) return;
        var (ok, msg) = await _orch.RetryTransferAsync(row.ActiveJobId.Value);
        DailyEditErrorText.Text = msg;
        DailyEditErrorText.Foreground = ok ? ThemeOkBrush : ThemeErrBrush;
        await RefreshDailyTransferStatusesAsync();
        TransfersUpdatedByDeck?.Invoke();
    }

    private async void DailyCancelSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DailySyncGrid.SelectedItem is not DailySyncRow row || !row.ActiveJobId.HasValue || _orch == null) return;
        var (ok, msg) = await _orch.CancelTransferAsync(row.ActiveJobId.Value);
        DailyEditErrorText.Text = msg;
        DailyEditErrorText.Foreground = ok ? ThemeWarnBrush : ThemeErrBrush;
        await RefreshDailyTransferStatusesAsync();
        TransfersUpdatedByDeck?.Invoke();
    }
}
