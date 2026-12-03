using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow : Window
{
    private readonly EngineRpcClient _rpc = new();
    private readonly PreviewShmReader _shm = new();
    private readonly AudioMonitorPlayer _audioMonitor = new();
    private readonly ControllerLogger _ctrlLog = new();
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _previewTimer;

    private readonly ObservableCollection<PlaylistItemDto> _playlist = new();
    private readonly ObservableCollection<ClipMetadataDto> _filteredClips = new();
    private readonly ObservableCollection<DetectedDeviceDto> _detectedDevices = new();
    private readonly ObservableCollection<LogEntryDto> _visibleLogs = new();
    private readonly ObservableCollection<LogoFileDto> _logoFiles = new();
    private readonly ObservableCollection<LogoFileDto> _bannerFiles = new();
    private readonly ObservableCollection<string> _systemFonts = new();
    private List<ClipMetadataDto> _allClips = new();
    private List<LogEntryDto> _engineLogsCache = new();
    private string _selectedLogCategory = "ALL";
    private bool _wasConnected;
    private bool _cgLogoOn;
    private bool _cgBannerOn;
    private bool _cgSubtitleOn;
    private bool _cgClockOn;
    private bool _cgHtmlOn;
    private bool _cgUpdatingUi;

    private readonly ProgressBar[] _pgmVuBars = new ProgressBar[8];

    private bool _liveOverrideActive;
    private bool _emergencySlateActive;
    private bool _bypassRelayActive;
    private bool _headphoneActive;
    private bool _pollingBusy;
    private bool _remotePreviewBusy;
    private bool _clipsIndexing;
    private int _tickCounter;
    private long _lastRemotePreviewSeq;
    private long _lastClipRemainingFrames;
    private string _lastActiveItemId = "";
    private string _lastCuedItemId = "";
    private string _lastTransportState = "STOPPED";

    public MainWindow()
    {
        InitializeComponent();

        PlaylistGrid.ItemsSource = _playlist;
        ClipsGrid.ItemsSource = _filteredClips;
        HwDeviceCombo.ItemsSource = _detectedDevices;
        LogsGrid.ItemsSource = _visibleLogs;
        CgLogoFileCombo.ItemsSource = _logoFiles;
        CgBannerFileCombo.ItemsSource = _bannerFiles;
        CgClockFontCombo.ItemsSource = _systemFonts;
        CgSubtitleFontCombo.ItemsSource = _systemFonts;
        _ctrlLog.Info("Controller", "Broadcast Playout MCR Controller başlatıldı.");
        RefreshVisibleLogs();

        BuildVuMeters(ProgramVuGrid, _pgmVuBars);

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _telemetryTimer.Tick += TelemetryTimer_Tick;

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) }; // 25 fps
        _previewTimer.Tick += PreviewTimer_Tick;

        Loaded += async (_, _) =>
        {
            _telemetryTimer.Start();
            _previewTimer.Start();
            await TryConnectAsync();
        };

        Closed += (_, _) =>
        {
            _telemetryTimer.Stop();
            _previewTimer.Stop();
            _audioMonitor.Dispose();
            _shm.Dispose();
            _rpc.Dispose();
        };
    }

    private static void BuildVuMeters(System.Windows.Controls.Primitives.UniformGrid grid, ProgressBar[] target)
    {
        grid.Children.Clear();
        for (int i = 0; i < target.Length; i++)
        {
            var pb = new ProgressBar
            {
                Orientation = Orientation.Vertical,
                Minimum = -60,
                Maximum = 0,
                Value = -60,
                Margin = new Thickness(1, 0, 1, 0),
                Background = new SolidColorBrush(Color.FromRgb(22, 27, 36)),
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(67, 160, 71))
            };
            target[i] = pb;
            grid.Children.Add(pb);
        }
    }

    private static void UpdateVuBars(ProgressBar[] bars, double[] values)
    {
        if (values == null) return;
        for (int i = 0; i < bars.Length && i < values.Length; i++)
        {
            double db = Math.Clamp(values[i], -60.0, 0.0);
            bars[i].Value = db;
            if (db > -6.0)
                bars[i].Foreground = Brushes.Red;
            else if (db > -18.0)
                bars[i].Foreground = Brushes.Gold;
            else
                bars[i].Foreground = new SolidColorBrush(Color.FromRgb(67, 160, 71));
        }
    }

    private async Task TryConnectAsync()
    {
        string host = HostBox.Text.Trim();
        if (!int.TryParse(PortBox.Text.Trim(), out int port)) port = 9550;

        bool ok = await _rpc.ConnectAsync(host, port);
        UpdateConnectionIndicator(ok);
        if (ok)
        {
            _ctrlLog.Info("Connection", $"Engine bağlantısı kuruldu: {host}:{port}");
            await RefreshClipsAsync();
            await RefreshPlaylistAsync();
            await RefreshHardwareDiscoveryAndConfigAsync();
            await RefreshGraphicsAllAsync();
            await RefreshLogsAsync();
        }
        else
        {
            _ctrlLog.Warn("Connection", $"Engine bağlantısı başarısız: {host}:{port}");
            RefreshVisibleLogs();
        }
    }

    private void UpdateConnectionIndicator(bool connected)
    {
        if (_wasConnected && !connected)
        {
            _ctrlLog.Error("Connection", "Engine bağlantısı koptu!");
            RefreshVisibleLogs();
        }
        _wasConnected = connected;
        ConnectionDot.Background = connected
            ? new SolidColorBrush(Color.FromRgb(67, 160, 71))
            : new SolidColorBrush(Color.FromRgb(229, 57, 53));
        ConnectBtn.Content = connected ? "Bağlı" : "Bağlan";
    }

    private async void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        if (_shm.IsOpen)
        {
            _shm.PollUpdate();
            return;
        }

        // Remote LAN MJPEG preview fallback (when connected to Dell EMC over network)
        if (!_rpc.IsConnected || _remotePreviewBusy) return;
        _remotePreviewBusy = true;
        try
        {
            var resp = await _rpc.CallAsync("preview.get_frame");
            if (!resp.Ok) return;
            long seq = resp.Result.TryGetProperty("seq", out var sEl) ? sEl.GetInt64() : 0;
            if (seq == 0 || seq == _lastRemotePreviewSeq) return;
            _lastRemotePreviewSeq = seq;

            if (resp.Result.TryGetProperty("program_jpeg", out var pEl))
            {
                string? b64 = pEl.GetString();
                if (!string.IsNullOrEmpty(b64))
                    ProgramPreviewImage.Source = DecodeBase64Jpeg(b64);
            }
        }
        catch { }
        finally
        {
            _remotePreviewBusy = false;
        }
    }

    private static BitmapImage DecodeBase64Jpeg(string b64)
    {
        byte[] bytes = Convert.FromBase64String(b64);
        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        if (_pollingBusy) return;
        _pollingBusy = true;
        try
        {
            if (!_rpc.IsConnected)
            {
                UpdateConnectionIndicator(false);
                return;
            }

            var resp = await _rpc.CallAsync("system.get_status");
            if (!resp.Ok)
            {
                UpdateConnectionIndicator(false);
                return;
            }

            UpdateConnectionIndicator(true);
            var st = JsonSerializer.Deserialize<EngineStatusDto>(resp.Result.GetRawText());
            if (st != null)
            {
                ApplyStatus(st);
            }

            _tickCounter++;
            if (_tickCounter % 3 == 0)
            {
                await RefreshPlaylistAsync();
            }
            if (_tickCounter % 5 == 0)
            {
                await RefreshLogsAsync();
            }
            if (_clipsIndexing && _tickCounter % 10 == 0)
            {
                await RefreshClipsAsync(false);
            }
        }
        finally
        {
            _pollingBusy = false;
        }
    }

    private static string FramesToTc(long frames, bool allowOver24Hours = false)
    {
        if (frames < 0) frames = 0;
        const long fps = 25;
        long ff = frames % fps;
        long totalSec = frames / fps;
        long ss = totalSec % 60;
        long totalMin = totalSec / 60;
        long mm = totalMin % 60;
        long hh = allowOver24Hours ? (totalMin / 60) : ((totalMin / 60) % 24);
        return $"{hh:D2}:{mm:D2}:{ss:D2}:{ff:D2}";
    }

    private static string FramesToHms(long frames)
    {
        if (frames < 0) frames = 0;
        long totalSec = frames / 25;
        long ss = totalSec % 60;
        long totalMin = totalSec / 60;
        long mm = totalMin % 60;
        long hh = totalMin / 60;
        return $"{hh:D2}:{mm:D2}:{ss:D2}";
    }

    private void UpdatePlaylistDurationStats()
    {
        long totalFrames = 0;
        long remainingFrames = 0;
        int doneCount = 0;
        int activeIdx = -1;

        for (int i = 0; i < _playlist.Count; i++)
        {
            var it = _playlist[i];
            totalFrames += Math.Max(0, it.DurationFrames);
            if (it.State == "DONE") doneCount++;
            if (it.State == "ON_AIR" || (!string.IsNullOrEmpty(_lastActiveItemId) && it.Id == _lastActiveItemId))
                activeIdx = i;
        }

        if (_lastTransportState == "PLAYING" || _lastTransportState == "PAUSED")
        {
            remainingFrames = Math.Max(0, _lastClipRemainingFrames);
            int startAfter = activeIdx >= 0 ? activeIdx + 1 : 0;
            for (int i = startAfter; i < _playlist.Count; i++)
            {
                if (_playlist[i].State != "ERROR")
                    remainingFrames += Math.Max(0, _playlist[i].DurationFrames);
            }
        }
        else
        {
            foreach (var it in _playlist)
            {
                if (it.State != "DONE" && it.State != "ERROR")
                    remainingFrames += Math.Max(0, it.DurationFrames);
            }
            if (remainingFrames == 0) remainingFrames = totalFrames;
        }

        PlaylistTotalText.Text = FramesToTc(totalFrames, allowOver24Hours: true);
        PlaylistRemainingText.Text = FramesToTc(remainingFrames, allowOver24Hours: true);
        PlaylistCountText.Text = $"Liste: {_playlist.Count} klip ({doneCount} tamamlandı)";
        PlaylistHeaderSummary.Text = $"  —  {_playlist.Count} öğe | Kalan: {FramesToHms(remainingFrames)} | Toplam: {FramesToHms(totalFrames)}";

        if (remainingFrames > 0)
        {
            var eta = DateTime.Now.AddSeconds(remainingFrames / 25.0);
            int dayDiff = (eta.Date - DateTime.Now.Date).Days;
            string dayPrefix = dayDiff > 0 ? $"+{dayDiff}g " : "";
            PlaylistEtaText.Text = $"Tahmini Bitiş: {dayPrefix}{eta:HH:mm:ss}";
        }
        else
        {
            PlaylistEtaText.Text = "Tahmini Bitiş: --:--:--";
        }

        var cued = _playlist.FirstOrDefault(x =>
            (!string.IsNullOrEmpty(_lastCuedItemId) && x.Id == _lastCuedItemId) || x.State == "CUED");
        CuedClipDurText.Text = cued != null ? cued.DurationTc : "--:--:--:--";
    }

    private void ApplyStatus(EngineStatusDto st)
    {
        // Attach zero-copy Shared Memory preview if connecting locally
        if (!string.IsNullOrEmpty(st.PreviewShm) && !_shm.IsOpen && (HostBox.Text.Trim() == "127.0.0.1" || HostBox.Text.Trim().Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            if (_shm.TryOpen(st.PreviewShm))
            {
                ProgramPreviewImage.Source = _shm.ProgramBitmap;
            }
        }

        BadgeRole.Text = $"{st.Role.ToUpperInvariant()} ({st.NodeId}) | {st.VideoStandard}";
        BadgeHardware.Text = $"HW: {st.Hardware.DeviceName}";
        if (string.IsNullOrEmpty(ClipsDirLabel.Text) || ClipsDirLabel.Text == "D:\\Clips")
            ClipsDirLabel.Text = st.ClipsDirectory;

        string refSrc = string.IsNullOrEmpty(st.Hardware.ReferenceSourceActive) ? "Ref" : st.Hardware.ReferenceSourceActive;
        string refFmt = string.IsNullOrEmpty(st.Hardware.ReferenceFormat) ? "--" : st.Hardware.ReferenceFormat;
        bool refOk = st.Hardware.GenlockLocked && st.Hardware.ReferenceRateMatch;

        BadgeGenlock.Text = !st.Hardware.ReferenceRateMatch
            ? $"REF MISMATCH ({refFmt})"
            : (st.Hardware.GenlockLocked ? $"REF: {refSrc} ({refFmt})" : $"REF: UNLOCK ({refFmt})");
        BadgeGenlockBorder.Background = refOk
            ? new SolidColorBrush(Color.FromRgb(27, 58, 36))
            : new SolidColorBrush(Color.FromRgb(84, 24, 24));
        BadgeGenlock.Foreground = refOk ? Brushes.LightGreen : Brushes.LightCoral;

        TransportRefStatusText.Text = !st.Hardware.ReferenceRateMatch
            ? $"UYUMSUZ! BNC={refFmt} → {refSrc} (Kopma:{st.Hardware.GenlockUnlockEvents})"
            : $"{refSrc} | BNC: {refFmt} | {(st.Hardware.GenlockLocked ? "KİLİTLİ" : "KOPUK")} (Kopma:{st.Hardware.GenlockUnlockEvents})";
        TransportRefStatusText.Foreground = refOk ? Brushes.LightGreen : Brushes.LightCoral;

        HwRefDiagText.Text =
            $"Aktif Saat: {refSrc} | BNC Sinyal: {refFmt} | 50Hz Uyum: {(st.Hardware.ReferenceRateMatch ? "OK" : "UYUMSUZ!")} | " +
            $"Durum: {(st.Hardware.GenlockLocked ? "KİLİTLİ" : "KİLİTSİZ")} | Kopma: {st.Hardware.GenlockUnlockEvents}";
        HwRefDiagText.Foreground = refOk ? Brushes.LightGreen : Brushes.LightCoral;

        BadgeBuffer.Text = $"BUF: {st.PlayoutBufferDepth}/{st.PlayoutBufferCapacity} | DROP: {st.Hardware.OutputDroppedFrames} | AUD: {st.AudioShortfallFrames}";
        BadgeSys.Text = $"CPU: {st.System.ProcessCpuPercent:F1}% | RAM: {st.System.ProcessRamMb:F0} MB";

        // Update Health & Soak-Test Tab
        var up = TimeSpan.FromSeconds(Math.Max(0, st.System.UptimeSeconds));
        HealthVideoText.Text =
            $"Toplam Kare : {st.TotalProgramFrames:N0}\n" +
            $"HW Drop/DMA : {st.Hardware.OutputDroppedFrames} (BadXfer:{st.Hardware.OutputBadXfers})\n" +
            $"Underrun    : {st.UnderrunFrames} | Gapless: {st.GaplessSwitches}\n" +
            $"Decode (ms) : {st.AvgDecodeMs:F2} / max {st.MaxDecodeMs:F2}\n" +
            $"Ref/Genlock : {refSrc} ({refFmt}, Kopma:{st.Hardware.GenlockUnlockEvents})";

        double ch1 = st.ProgramVuDbfs.Length > 0 ? st.ProgramVuDbfs[0] : -96;
        double ch2 = st.ProgramVuDbfs.Length > 1 ? st.ProgramVuDbfs[1] : -96;
        HealthAudioText.Text =
            $"Ses Kaybı   : {st.AudioShortfallFrames}\n" +
            $"Sessizlik   : {st.AudioSilenceFrames} kare\n" +
            $"Clipping    : {st.AudioClipFrames} kare\n" +
            $"Ch1 / Ch2   : {ch1:F1} / {ch2:F1} dBFS\n" +
            $"SDI In      : {st.Hardware.InputFrames:N0} ({st.Hardware.SdiInputFormat})";

        HealthSysText.Text =
            $"Motor CPU   : {st.System.ProcessCpuPercent:F1}%\n" +
            $"Sunucu CPU  : {st.System.SystemCpuPercent:F1}%\n" +
            $"Motor RAM   : {st.System.ProcessRamMb:F0} MB (Priv {st.System.ProcessPrivateMb:F0})\n" +
            $"Sunucu RAM  : {st.System.SystemRamUsedMb / 1024.0:F1} / {st.System.SystemRamTotalMb / 1024.0:F1} GB\n" +
            $"Pool / Up   : {st.FramePoolInUse}/{st.FramePoolCapacity} (Ovf:{st.FramePoolOverflows}) | {up:hh\\:mm\\:ss}";

        if (!string.IsNullOrEmpty(st.TelemetryCsvPath))
            HealthCsvPathText.Text = st.TelemetryCsvPath;

        if (st.Hardware.SdiPorts != null && st.Hardware.SdiPorts.Count > 0)
            SdiPortsItems.ItemsSource = st.Hardware.SdiPorts;

        // Tally state
        _liveOverrideActive = st.LiveOverride;
        _emergencySlateActive = st.EmergencySlate;
        _bypassRelayActive = st.Hardware.BypassRelayEngaged;
        _lastClipRemainingFrames = st.ClipRemainingFrames;
        _lastActiveItemId = st.ActiveItemId;
        _lastCuedItemId = st.CuedItemId;
        _lastTransportState = st.TransportState;

        if (st.EmergencySlate)
        {
            ProgramTallyBadge.Background = new SolidColorBrush(Color.FromRgb(183, 28, 28));
            ProgramTallyText.Text = "EMERGENCY SLATE";
        }
        else if (st.LiveOverride || st.ActiveSource == "LIVE_SDI")
        {
            ProgramTallyBadge.Background = new SolidColorBrush(Color.FromRgb(245, 124, 0));
            ProgramTallyText.Text = "ON AIR — LIVE SDI";
        }
        else if (st.TransportState == "PLAYING")
        {
            ProgramTallyBadge.Background = new SolidColorBrush(Color.FromRgb(229, 57, 53));
            ProgramTallyText.Text = "ON AIR — PLAYOUT";
        }
        else if (st.TransportState == "PAUSED")
        {
            ProgramTallyBadge.Background = new SolidColorBrush(Color.FromRgb(251, 192, 45));
            ProgramTallyText.Text = "HOLD / PAUSED";
        }
        else
        {
            ProgramTallyBadge.Background = new SolidColorBrush(Color.FromRgb(69, 90, 100));
            ProgramTallyText.Text = "STANDBY";
        }

        ActiveClipTitle.Text = string.IsNullOrEmpty(st.ActiveItemTitle) ? st.ActiveSource : st.ActiveItemTitle;
        CuedClipTitle.Text = string.IsNullOrEmpty(st.CuedItemTitle) ? "--" : st.CuedItemTitle;

        // Active Clip Timing, Progress & Color Countdown
        ProgramTcText.Text = st.ProgramTc;
        RemainingTcText.Text = st.ClipRemainingTc;
        ClipTotalTcText.Text = FramesToTc(st.ClipTotalFrames);
        ClipElapsedTcText.Text = FramesToTc(st.ClipCurrentFrame);

        double pct = st.ClipTotalFrames > 0
            ? Math.Clamp(100.0 * st.ClipCurrentFrame / st.ClipTotalFrames, 0.0, 100.0)
            : 0.0;
        ClipProgressBar.Value = pct;
        ClipProgressPctText.Text = $"{pct:F0}%";

        double remSec = st.ClipRemainingFrames / 25.0;
        if (st.TransportState == "PLAYING" && st.ClipTotalFrames > 0 && remSec <= 10.0)
        {
            RemainingTcText.Foreground = new SolidColorBrush(Color.FromRgb(255, 82, 82));
            ClipProgressBar.Foreground = new SolidColorBrush(Color.FromRgb(229, 57, 53));
        }
        else if (st.TransportState == "PLAYING" && st.ClipTotalFrames > 0 && remSec <= 30.0)
        {
            RemainingTcText.Foreground = new SolidColorBrush(Color.FromRgb(255, 167, 38));
            ClipProgressBar.Foreground = new SolidColorBrush(Color.FromRgb(251, 140, 0));
        }
        else
        {
            RemainingTcText.Foreground = new SolidColorBrush(Color.FromRgb(255, 213, 79));
            ClipProgressBar.Foreground = new SolidColorBrush(Color.FromRgb(67, 160, 71));
        }

        UpdatePlaylistDurationStats();
        UpdateVuBars(_pgmVuBars, st.ProgramVuDbfs);

        // Button highlights
        LiveOverrideBtn.Background = _liveOverrideActive
            ? new SolidColorBrush(Color.FromRgb(230, 81, 0))
            : new SolidColorBrush(Color.FromRgb(93, 64, 55));
        EmergencySlateBtn.Background = _emergencySlateActive
            ? new SolidColorBrush(Color.FromRgb(211, 47, 47))
            : new SolidColorBrush(Color.FromRgb(74, 28, 28));
        BypassRelayBtn.Background = _bypassRelayActive
            ? new SolidColorBrush(Color.FromRgb(251, 140, 0))
            : new SolidColorBrush(Color.FromRgb(38, 50, 56));

        if (st.Graphics != null)
        {
            UpdateCgTallyButtons(st.Graphics);
        }
    }

    private async Task RefreshPlaylistAsync()
    {
        var resp = await _rpc.CallAsync("playlist.get");
        if (!resp.Ok || !resp.Result.TryGetProperty("items", out var itemsEl)) return;
        var items = JsonSerializer.Deserialize<List<PlaylistItemDto>>(itemsEl.GetRawText()) ?? new();

        string? selectedId = (PlaylistGrid.SelectedItem as PlaylistItemDto)?.Id;
        _playlist.Clear();
        foreach (var it in items) _playlist.Add(it);

        if (selectedId != null)
        {
            var match = _playlist.FirstOrDefault(x => x.Id == selectedId);
            if (match != null) PlaylistGrid.SelectedItem = match;
        }
        UpdatePlaylistDurationStats();
    }

    private async Task RefreshClipsAsync(bool rescan = false)
    {
        var resp = await _rpc.CallAsync("clips.list", new { mxf_only = true, rescan });
        if (!resp.Ok || !resp.Result.TryGetProperty("clips", out var clipsEl)) return;
        _clipsIndexing = resp.Result.TryGetProperty("indexing", out var idxEl) && idxEl.GetBoolean();
        _allClips = JsonSerializer.Deserialize<List<ClipMetadataDto>>(clipsEl.GetRawText()) ?? new();
        ApplyClipFilter();
        string dir = resp.Result.TryGetProperty("directory", out var dirEl) ? (dirEl.GetString() ?? "D:\\Clips") : "D:\\Clips";
        ClipsDirLabel.Text = _clipsIndexing
            ? $"{dir} ({_allClips.Count} klip — metadata taranıyor...)"
            : $"{dir} ({_allClips.Count} klip)";
    }

    private void ApplyClipFilter()
    {
        string q = ClipFilterBox.Text.Trim();
        _filteredClips.Clear();
        foreach (var c in _allClips)
        {
            if (string.IsNullOrEmpty(q) || c.FileName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _filteredClips.Add(c);
            }
        }
    }

    private async Task RefreshLogsAsync()
    {
        if (!_rpc.IsConnected)
        {
            RefreshVisibleLogs();
            return;
        }

        string catParam = _selectedLogCategory == "CONTROLLER" ? "ALL" : _selectedLogCategory;
        var resp = await _rpc.CallAsync("system.get_logs", new { limit = 300, category = catParam });
        if (!resp.Ok || !resp.Result.TryGetProperty("entries", out var entriesEl)) return;

        _engineLogsCache = JsonSerializer.Deserialize<List<LogEntryDto>>(entriesEl.GetRawText()) ?? new();

        long engineAlarmCount = resp.Result.TryGetProperty("alarm_count", out var acEl)
            ? acEl.GetInt64()
            : _engineLogsCache.Count(e => e.IsAlarm);
        long ctrlAlarmCount = _ctrlLog.GetEntries().Count(e => e.IsAlarm);
        long totalAlarms = engineAlarmCount + ctrlAlarmCount;

        LogCatAlarmsBtn.Content = $"⚠ Alarmlar ({totalAlarms})";
        LogCatAlarmsBtn.Background = totalAlarms > 0
            ? new SolidColorBrush(Color.FromRgb(150, 32, 32))
            : new SolidColorBrush(Color.FromRgb(42, 32, 34));

        if (resp.Result.TryGetProperty("log_day_dir", out var dirEl))
        {
            string? d = dirEl.GetString();
            if (!string.IsNullOrEmpty(d))
                LogFolderInfoText.Text = $"Sunucu Günlükleri: {d}  |  Controller: {_ctrlLog.CurrentDayDir}";
        }

        RefreshVisibleLogs();
    }

    private void RefreshVisibleLogs()
    {
        if (LogsGrid == null || LogSearchBox == null || LogLevelCombo == null) return;

        string search = LogSearchBox.Text.Trim();
        string levelTag = (LogLevelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ALL";

        IEnumerable<LogEntryDto> source;
        if (_selectedLogCategory == "CONTROLLER")
        {
            source = _ctrlLog.GetEntries();
        }
        else if (_selectedLogCategory == "ALL")
        {
            source = _engineLogsCache
                .Concat(_ctrlLog.GetEntries())
                .OrderBy(e => e.Timestamp, StringComparer.Ordinal);
        }
        else if (_selectedLogCategory == "ALARMS")
        {
            source = _engineLogsCache.Where(e => e.IsAlarm)
                .Concat(_ctrlLog.GetEntries().Where(e => e.IsAlarm))
                .OrderBy(e => e.Timestamp, StringComparer.Ordinal);
        }
        else if (_selectedLogCategory == "AV")
        {
            source = _engineLogsCache.Where(e => e.ResolvedCategory is "VIDEO" or "AUDIO");
        }
        else
        {
            source = _engineLogsCache.Where(e => e.ResolvedCategory == _selectedLogCategory);
        }

        if (levelTag == "WARN")
            source = source.Where(e => e.Level is "WARN" or "ERROR" or "FATAL");
        else if (levelTag == "ERROR")
            source = source.Where(e => e.Level is "ERROR" or "FATAL");

        if (!string.IsNullOrEmpty(search))
        {
            source = source.Where(e =>
                e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.Component.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.GroupLabel.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var list = source.TakeLast(300).ToList();
        _visibleLogs.Clear();
        foreach (var item in list) _visibleLogs.Add(item);

        if (LogAutoScrollCheck?.IsChecked == true && _visibleLogs.Count > 0)
        {
            LogsGrid.ScrollIntoView(_visibleLogs[^1]);
        }
    }

    private async void LogCategoryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string cat) return;
        _selectedLogCategory = cat;

        var defaultBg = new SolidColorBrush(Color.FromRgb(30, 37, 52));
        var activeBg = new SolidColorBrush(Color.FromRgb(21, 101, 192));
        Button[] allBtns = { LogCatAllBtn, LogCatPlayoutBtn, LogCatAvBtn, LogCatHwBtn, LogCatSysBtn, LogCatCtrlBtn };
        foreach (var b in allBtns) b.Background = (b == btn) ? activeBg : defaultBg;

        await RefreshLogsAsync();
    }

    private void LogFilterChanged(object sender, EventArgs e) => RefreshVisibleLogs();

    private void OpenControllerLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_ctrlLog.CurrentDayDir);
            Process.Start(new ProcessStartInfo("explorer.exe", _ctrlLog.CurrentDayDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _ctrlLog.Warn("Controller", "Log klasörü açılamadı: " + ex.Message);
        }
    }

    // =========================================================================
    // UI EVENT HANDLERS
    // =========================================================================

    private async void ConnectBtn_Click(object sender, RoutedEventArgs e) => await TryConnectAsync();

    private async void PlayBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: PLAY");
        var r = await _rpc.CallAsync("transport.play");
        if (!r.Ok)
        {
            _ctrlLog.Error("Operator", "PLAY hatası: " + r.Error);
            MessageBox.Show(r.Error, "Play Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshVisibleLogs();
    }

    private async void TakeNextBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: TAKE NEXT");
        var r = await _rpc.CallAsync("transport.next");
        if (!r.Ok)
        {
            _ctrlLog.Warn("Operator", "TAKE NEXT: " + r.Error);
            MessageBox.Show(r.Error, "Take Next", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        RefreshVisibleLogs();
    }

    private async void PauseBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: HOLD / PAUSE");
        await _rpc.CallAsync("transport.pause");
        RefreshVisibleLogs();
    }

    private async void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: STOP");
        await _rpc.CallAsync("transport.stop");
        RefreshVisibleLogs();
    }

    private async void LiveOverrideBtn_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_liveOverrideActive;
        _ctrlLog.Info("Operator", $"LIVE SDI OVERRIDE -> {(next ? "AÇIK" : "KAPALI")}");
        await _rpc.CallAsync("transport.take_live", new { enabled = next });
        RefreshVisibleLogs();
    }

    private async void EmergencySlateBtn_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_emergencySlateActive;
        _ctrlLog.Warn("Operator", $"ACİL SLATE -> {(next ? "AÇIK" : "KAPALI")}");
        await _rpc.CallAsync("transport.emergency_slate", new { enabled = next });
        RefreshVisibleLogs();
    }

    private async void BypassRelayBtn_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_bypassRelayActive;
        _ctrlLog.Warn("Operator", $"BYPASS RELAY -> {(next ? "AÇIK (E-E)" : "KAPALI (PLAYOUT)")}");
        await _rpc.CallAsync("hardware.set_bypass", new { enabled = next });
        RefreshVisibleLogs();
    }

    private void HeadphoneBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected)
        {
            _audioMonitor.Stop();
            _headphoneActive = false;
            UpdateHeadphoneButton();
            return;
        }

        _headphoneActive = !_headphoneActive;
        string host = HostBox.Text.Trim();
        if (!int.TryParse(PortBox.Text.Trim(), out int port)) port = 9550;

        if (_headphoneActive)
        {
            _audioMonitor.Start(host, port, "program");
            _ctrlLog.Info("AudioMonitor", "Kulaklık dinleme açıldı: PGM");
        }
        else
        {
            _audioMonitor.Stop();
            _ctrlLog.Info("AudioMonitor", "Kulaklık dinleme kapatıldı.");
        }
        UpdateHeadphoneButton();
        RefreshVisibleLogs();
    }

    private void UpdateHeadphoneButton()
    {
        if (_headphoneActive)
        {
            HeadphoneBtn.Content = "🎧 KULAKLIK: AÇIK (PGM)";
            HeadphoneBtn.Background = new SolidColorBrush(Color.FromRgb(46, 125, 50));
            HeadphoneBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(102, 187, 106));
        }
        else
        {
            HeadphoneBtn.Content = "🎧 KULAKLIK: KAPALI";
            HeadphoneBtn.Background = new SolidColorBrush(Color.FromRgb(38, 50, 56));
            HeadphoneBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(84, 110, 122));
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _audioMonitor.Volume = (float)(e.NewValue / 100.0);
    }

    private async void RefreshClipsBtn_Click(object sender, RoutedEventArgs e) => await RefreshClipsAsync(true);
    private void ClipFilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyClipFilter();

    private async void AddSelectedClipBtn_Click(object sender, RoutedEventArgs e) => await AddSelectedClipAsync();
    private async void ClipsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await AddSelectedClipAsync();

    private async Task AddSelectedClipAsync()
    {
        if (ClipsGrid.SelectedItem is not ClipMetadataDto clip) return;
        var r = await _rpc.CallAsync("playlist.add_clip", new { path = clip.FilePath, in_frame = 0, out_frame = -1, loop = false });
        if (r.Ok) _ctrlLog.Info("Operator", "Akışa klip eklendi: " + clip.FileName);
        else
        {
            _ctrlLog.Error("Operator", "Klip ekleme hatası: " + r.Error);
            MessageBox.Show(r.Error, "Klip Ekleme Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshPlaylistAsync();
        RefreshVisibleLogs();
    }

    private async void AddLiveItemBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Akışa LIVE SDI IN eklendi.");
        await _rpc.CallAsync("playlist.add_live", new { title = "LIVE SDI IN", duration_frames = 0 });
        await RefreshPlaylistAsync();
    }

    private async void CueSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistItemDto item) return;
        var r = await _rpc.CallAsync("transport.cue", new { item_id = item.Id });
        if (r.Ok) _ctrlLog.Info("Operator", "Cue edildi: " + item.Title);
        else
        {
            _ctrlLog.Error("Operator", "Cue hatası: " + r.Error);
            MessageBox.Show(r.Error, "Cue Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshPlaylistAsync();
        RefreshVisibleLogs();
    }

    private async void MoveUpBtn_Click(object sender, RoutedEventArgs e)
    {
        int idx = PlaylistGrid.SelectedIndex;
        if (idx <= 0 || PlaylistGrid.SelectedItem is not PlaylistItemDto item) return;
        await _rpc.CallAsync("playlist.move", new { item_id = item.Id, to_index = idx - 1 });
        await RefreshPlaylistAsync();
    }

    private async void MoveDownBtn_Click(object sender, RoutedEventArgs e)
    {
        int idx = PlaylistGrid.SelectedIndex;
        if (idx < 0 || idx >= _playlist.Count - 1 || PlaylistGrid.SelectedItem is not PlaylistItemDto item) return;
        await _rpc.CallAsync("playlist.move", new { item_id = item.Id, to_index = idx + 1 });
        await RefreshPlaylistAsync();
    }

    private async void RemoveItemBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistItemDto item) return;
        await _rpc.CallAsync("playlist.remove", new { item_id = item.Id });
        await RefreshPlaylistAsync();
    }

    private async void ClearPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Warn("Operator", "Yayın akışı temizlendi.");
        await _rpc.CallAsync("playlist.clear");
        await RefreshPlaylistAsync();
        RefreshVisibleLogs();
    }

    // =========================================================================
    // HEALTH & HARDWARE I/O SETTINGS
    // =========================================================================

    private async void ResetHealthBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Test / sağlık sayaçları sıfırlandı.");
        await _rpc.CallAsync("health.reset");
        await RefreshLogsAsync();
    }

    private async void ScanHardwareBtn_Click(object sender, RoutedEventArgs e) =>
        await RefreshHardwareDiscoveryAndConfigAsync();

    private void HwDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private static void SelectComboByTag(ComboBox cb, string tagValue)
    {
        foreach (var item in cb.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = cbi;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private static int GetComboTagInt(ComboBox cb, int defVal)
    {
        if (cb.SelectedItem is ComboBoxItem cbi && int.TryParse(cbi.Tag?.ToString(), out int v)) return v;
        return defVal;
    }

    private async Task RefreshHardwareDiscoveryAndConfigAsync()
    {
        var enumResp = await _rpc.CallAsync("hardware.enumerate");
        if (enumResp.Ok && enumResp.Result.TryGetProperty("devices", out var devsEl))
        {
            var devs = JsonSerializer.Deserialize<List<DetectedDeviceDto>>(devsEl.GetRawText()) ?? new();
            _detectedDevices.Clear();
            foreach (var d in devs) _detectedDevices.Add(d);
        }

        var cfgResp = await _rpc.CallAsync("hardware.get_config");
        if (cfgResp.Ok)
        {
            var cfg = JsonSerializer.Deserialize<HardwareConfigDto>(cfgResp.Result.GetRawText());
            if (cfg != null)
            {
                var match = _detectedDevices.FirstOrDefault(d =>
                    d.Backend.Equals(cfg.Backend, StringComparison.OrdinalIgnoreCase) &&
                    d.DeviceIndex == cfg.DeviceIndex);
                if (match != null) HwDeviceCombo.SelectedItem = match;
                else if (_detectedDevices.Count > 0) HwDeviceCombo.SelectedIndex = 0;

                SelectComboByTag(HwSdiOut1Combo, cfg.SdiOutputChannel.ToString());
                SelectComboByTag(HwSdiOut2Combo, cfg.SdiOutputMirrorChannel.ToString());
                SelectComboByTag(HwSdiIn1Combo, cfg.SdiInputChannel.ToString());
                SelectComboByTag(HwSdiIn2Combo, cfg.SdiInputSecondaryChannel.ToString());
                SelectComboByTag(HwRefCombo, cfg.ReferenceSource);
                HwClipsDirBox.Text = cfg.ClipsDirectory;
            }
        }
    }

    private async void ApplyHardwareBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var dev = HwDeviceCombo.SelectedItem as DetectedDeviceDto;
        string backend = dev?.Backend ?? "aja";
        int devIdx = dev?.DeviceIndex ?? 0;
        string refSrc = (HwRefCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "external";

        HwApplyStatusText.Text = "Uygulanıyor...";
        HwApplyStatusText.Foreground = Brushes.Gold;

        var resp = await _rpc.CallAsync("hardware.apply_config", new
        {
            backend,
            device_index = devIdx,
            sdi_output_channel = GetComboTagInt(HwSdiOut1Combo, 1),
            sdi_output_mirror_channel = GetComboTagInt(HwSdiOut2Combo, 2),
            sdi_input_channel = GetComboTagInt(HwSdiIn1Combo, 3),
            sdi_input_secondary_channel = GetComboTagInt(HwSdiIn2Combo, 4),
            reference_source = refSrc,
            clips_directory = HwClipsDirBox.Text.Trim()
        });

        if (resp.Ok)
        {
            _ctrlLog.Info("Operator", $"Donanım ayarları uygulandı: backend={backend}, ref={refSrc}, out=SDI{GetComboTagInt(HwSdiOut1Combo, 1)}+SDI{GetComboTagInt(HwSdiOut2Combo, 2)}, in=SDI{GetComboTagInt(HwSdiIn1Combo, 3)}+SDI{GetComboTagInt(HwSdiIn2Combo, 4)}");
            HwApplyStatusText.Text = "✓ Kaydedildi ve donanıma uygulandı!";
            HwApplyStatusText.Foreground = Brushes.LightGreen;
            await RefreshHardwareDiscoveryAndConfigAsync();
            await RefreshClipsAsync(true);
            await RefreshLogsAsync();
        }
        else
        {
            _ctrlLog.Error("Operator", "Donanım uygulama hatası: " + resp.Error);
            HwApplyStatusText.Text = "Hata: " + resp.Error;
            HwApplyStatusText.Foreground = Brushes.LightCoral;
            RefreshVisibleLogs();
        }
    }

    // =========================================================================
    // BROADCAST GRAPHICS / CG OVERLAYS (LOGO, CLOCK, HTML / IMSAKIYE)
    // =========================================================================

    private void UpdateCgTallyButtons(GraphicsSummaryDto g)
    {
        _cgLogoOn = g.LogoEnabled;
        _cgBannerOn = g.BannerEnabled;
        _cgSubtitleOn = g.SubtitleEnabled;
        _cgClockOn = g.ClockEnabled;
        _cgHtmlOn = g.HtmlEnabled;

        var onBg = new SolidColorBrush(Color.FromRgb(46, 125, 50));
        var onBorder = new SolidColorBrush(Color.FromRgb(102, 187, 106));
        var offBg = new SolidColorBrush(Color.FromRgb(31, 41, 55));
        var offBorder = new SolidColorBrush(Color.FromRgb(71, 85, 105));

        QuickLogoBtn.Content = _cgLogoOn ? "● LOGO" : "LOGO";
        QuickLogoBtn.Background = _cgLogoOn ? onBg : offBg;
        QuickLogoBtn.BorderBrush = _cgLogoOn ? onBorder : offBorder;
        CgLogoToggleBtn.Content = _cgLogoOn ? "● LOGO AL (ON-AIR)" : "● LOGO VER (OFF)";
        CgLogoToggleBtn.Background = _cgLogoOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : new SolidColorBrush(Color.FromRgb(46, 125, 50));

        string logoMsg = !string.IsNullOrEmpty(g.LogoError)
            ? $"  •  Hata: {g.LogoError}"
            : (g.LogoLoading ? "  •  Yükleniyor..." : (g.LogoEnabled ? $"  •  YAYINDA ({Path.GetFileName(g.LogoFile)})" : "  •  Kapalı"));
        CgLogoStatusText.Text = logoMsg;
        CgLogoStatusText.Foreground = !string.IsNullOrEmpty(g.LogoError) ? Brushes.LightCoral : (g.LogoEnabled ? Brushes.LightGreen : Brushes.LightGray);

        QuickBannerBtn.Content = _cgBannerOn ? "● BANT" : "BANT";
        QuickBannerBtn.Background = _cgBannerOn ? new SolidColorBrush(Color.FromRgb(123, 31, 162)) : offBg;
        QuickBannerBtn.BorderBrush = _cgBannerOn ? new SolidColorBrush(Color.FromRgb(206, 147, 216)) : offBorder;
        CgBannerToggleBtn.Content = _cgBannerOn ? "● BANT AL (ON-AIR)" : "● BANT VER (OFF)";
        CgBannerToggleBtn.Background = _cgBannerOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : new SolidColorBrush(Color.FromRgb(106, 27, 154));

        string banMsg = !string.IsNullOrEmpty(g.BannerError)
            ? $"  •  Hata: {g.BannerError}"
            : (_cgBannerOn
                ? $"  •  YAYINDA ({Path.GetFileName(g.BannerFile)} {(g.BannerTotalFrames > 1 ? $"{g.BannerFrameIndex}/{g.BannerTotalFrames}" : "")})"
                : "  •  Kapalı");
        CgBannerStatusText.Text = banMsg;
        CgBannerStatusText.Foreground = !string.IsNullOrEmpty(g.BannerError) ? Brushes.LightCoral : (_cgBannerOn ? Brushes.Plum : Brushes.LightGray);

        QuickSubtitleBtn.Content = _cgSubtitleOn ? "● ALTYAZI" : "ALTYAZI";
        QuickSubtitleBtn.Background = _cgSubtitleOn ? new SolidColorBrush(Color.FromRgb(0, 131, 143)) : offBg;
        QuickSubtitleBtn.BorderBrush = _cgSubtitleOn ? new SolidColorBrush(Color.FromRgb(77, 208, 225)) : offBorder;
        CgSubtitleToggleBtn.Content = _cgSubtitleOn ? "● ALTYAZI AL (ON-AIR)" : "● ALTYAZI VER (OFF)";
        CgSubtitleToggleBtn.Background = _cgSubtitleOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : new SolidColorBrush(Color.FromRgb(0, 131, 143));

        QuickClockBtn.Content = _cgClockOn ? "● SAAT" : "SAAT";
        QuickClockBtn.Background = _cgClockOn ? onBg : offBg;
        QuickClockBtn.BorderBrush = _cgClockOn ? onBorder : offBorder;
        CgClockToggleBtn.Content = _cgClockOn ? "● SAAT AL (ON-AIR)" : "● SAAT VER (OFF)";
        CgClockToggleBtn.Background = _cgClockOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : new SolidColorBrush(Color.FromRgb(46, 125, 50));

        QuickHtmlBtn.Content = _cgHtmlOn ? "● İMSAKİYE" : "İMSAKİYE";
        QuickHtmlBtn.Background = _cgHtmlOn ? onBg : offBg;
        QuickHtmlBtn.BorderBrush = _cgHtmlOn ? onBorder : offBorder;
        CgHtmlToggleBtn.Content = _cgHtmlOn ? "● İMSAKİYE AL (ON-AIR)" : "● İMSAKİYE VER (OFF)";
        CgHtmlToggleBtn.Background = _cgHtmlOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : new SolidColorBrush(Color.FromRgb(46, 125, 50));

        string htmlStatus = string.IsNullOrEmpty(g.HtmlStatus) ? (_cgHtmlOn ? "YAYINDA" : "Kapalı") : g.HtmlStatus;
        CgHtmlStatusText.Text = $"  •  {htmlStatus}";
        CgHtmlStatusText.Foreground = _cgHtmlOn ? (g.HtmlReady ? Brushes.LightGreen : Brushes.Gold) : Brushes.LightGray;

        HighlightLogoPreset(g.LogoFile);
    }

    private void HighlightLogoPreset(string activeFile)
    {
        string fn = Path.GetFileName(activeFile ?? "");
        var buttons = new[] { PresetLogoNormalBtn, PresetLogoCanliBtn, PresetLogoReklamBtn, PresetLogoTekrarBtn };
        foreach (var b in buttons)
        {
            bool match = !string.IsNullOrEmpty(fn) && string.Equals(fn, b.Tag?.ToString(), StringComparison.OrdinalIgnoreCase);
            b.Background = match ? new SolidColorBrush(Color.FromRgb(21, 101, 192)) : new SolidColorBrush(Color.FromRgb(30, 37, 52));
            b.BorderBrush = match ? new SolidColorBrush(Color.FromRgb(100, 181, 246)) : new SolidColorBrush(Color.FromRgb(54, 65, 86));
        }
    }

    private async Task RefreshGraphicsAllAsync()
    {
        if (!_rpc.IsConnected) return;
        _cgUpdatingUi = true;
        try
        {
            var fontsResp = await _rpc.CallAsync("graphics.list_fonts");
            if (fontsResp.Ok && fontsResp.Result.TryGetProperty("fonts", out var fEl))
            {
                var fonts = JsonSerializer.Deserialize<List<string>>(fEl.GetRawText()) ?? new();
                _systemFonts.Clear();
                foreach (var f in fonts) _systemFonts.Add(f);
            }

            var stResp = await _rpc.CallAsync("graphics.get_state");
            if (stResp.Ok)
            {
                var st = JsonSerializer.Deserialize<GraphicsFullStateDto>(stResp.Result.GetRawText());
                if (st != null)
                {
                    CgLogoDirBox.Text = string.IsNullOrEmpty(st.Logo.LogoDirectory) ? "D:\\Logo" : st.Logo.LogoDirectory;
                    CgLogoOffsetXBox.Text = st.Logo.OffsetX.ToString();
                    CgLogoOffsetYBox.Text = st.Logo.OffsetY.ToString();
                    CgLogoOpacityBox.Text = Math.Round(st.Logo.Opacity * 100.0).ToString("F0");
                    CgLogoFadeBox.Text = st.Logo.FadeMs.ToString();

                    CgClockXBox.Text = st.Clock.X.ToString();
                    CgClockYBox.Text = st.Clock.Y.ToString();
                    CgClockFontCombo.Text = st.Clock.FontFamily;
                    CgClockSizeBox.Text = st.Clock.FontSize.ToString();
                    CgClockBoldCheck.IsChecked = st.Clock.Bold;
                    SelectComboByTag(CgClockFormatCombo, st.Clock.Format);
                    CgClockColorBox.Text = st.Clock.TextColor;
                    CgClockBoxCheck.IsChecked = st.Clock.BoxEnabled;
                    CgClockShadowCheck.IsChecked = st.Clock.ShadowEnabled;

                    CgHtmlUrlBox.Text = st.Html.Url;
                    CgHtmlOpacityBox.Text = Math.Round(st.Html.Opacity * 100.0).ToString("F0");
                    CgHtmlFadeBox.Text = st.Html.FadeMs.ToString();

                    if (st.Banner != null)
                    {
                        CgBannerDirBox.Text = string.IsNullOrEmpty(st.Banner.BannerDirectory) ? "D:\\Logo\\banners" : st.Banner.BannerDirectory;
                        CgBannerLoopCheck.IsChecked = st.Banner.Loop;
                        CgBannerOffsetXBox.Text = st.Banner.OffsetX.ToString();
                        CgBannerOffsetYBox.Text = st.Banner.OffsetY.ToString();
                        CgBannerOpacityBox.Text = Math.Round(st.Banner.Opacity * 100.0).ToString("F0");
                    }

                    if (st.Subtitle != null)
                    {
                        CgSubtitleTextBox.Text = st.Subtitle.Text;
                        CgSubtitleScrollCheck.IsChecked = st.Subtitle.ScrollEnabled;
                        CgSubtitleSpeedBox.Text = st.Subtitle.ScrollSpeed.ToString();
                        CgSubtitleHeightBox.Text = st.Subtitle.BarHeight.ToString();
                        CgSubtitleYBox.Text = st.Subtitle.Y.ToString();
                        CgSubtitleFontCombo.Text = string.IsNullOrEmpty(st.Subtitle.FontFamily) ? "Segoe UI" : st.Subtitle.FontFamily;
                        CgSubtitleSizeBox.Text = st.Subtitle.FontSize.ToString();
                        CgSubtitleBoldCheck.IsChecked = st.Subtitle.Bold;
                        CgSubtitleBgColorBox.Text = string.IsNullOrEmpty(st.Subtitle.BgColor) ? "#FFFFFF" : st.Subtitle.BgColor;
                        CgSubtitleBgOpacityBox.Text = Math.Round(st.Subtitle.BgOpacity * 100.0).ToString("F0");
                        CgSubtitleTextColorBox.Text = string.IsNullOrEmpty(st.Subtitle.TextColor) ? "#0F172A" : st.Subtitle.TextColor;
                    }

                    await RefreshLogoFilesInternalAsync(CgLogoDirBox.Text.Trim(), st.Logo.FilePath);
                    await RefreshBannerFilesInternalAsync(CgBannerDirBox.Text.Trim(), st.Banner?.FilePath);
                    HighlightLogoPreset(st.Logo.FilePath);
                }
            }
        }
        finally
        {
            _cgUpdatingUi = false;
        }
    }

    private async Task RefreshLogoFilesInternalAsync(string directory, string? selectFile = null)
    {
        var resp = await _rpc.CallAsync("graphics.list_logos", new { directory });
        if (!resp.Ok || !resp.Result.TryGetProperty("files", out var filesEl)) return;
        var list = JsonSerializer.Deserialize<List<LogoFileDto>>(filesEl.GetRawText()) ?? new();
        _logoFiles.Clear();
        foreach (var f in list) _logoFiles.Add(f);

        if (!string.IsNullOrEmpty(selectFile))
        {
            string target = Path.GetFileName(selectFile);
            var match = _logoFiles.FirstOrDefault(x =>
                x.FileName.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                x.FullPath.Equals(selectFile, StringComparison.OrdinalIgnoreCase));
            if (match != null) CgLogoFileCombo.SelectedItem = match;
        }
    }

    private async void RefreshLogosBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        _cgUpdatingUi = true;
        try
        {
            string dir = CgLogoDirBox.Text.Trim();
            await _rpc.CallAsync("graphics.set_logo", new { logo_directory = dir });
            await RefreshLogoFilesInternalAsync(dir, (CgLogoFileCombo.SelectedItem as LogoFileDto)?.FileName);
        }
        finally
        {
            _cgUpdatingUi = false;
        }
    }

    private async void LogoPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || sender is not Button btn || btn.Tag is not string fileName) return;
        string dir = CgLogoDirBox.Text.Trim();
        _cgUpdatingUi = true;
        try
        {
            var match = _logoFiles.FirstOrDefault(x => x.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (match != null) CgLogoFileCombo.SelectedItem = match;
        }
        finally
        {
            _cgUpdatingUi = false;
        }

        _ctrlLog.Info("Operator", $"Logo seçildi: {fileName}");
        await SendLogoUpdateAsync(filePathOverride: fileName, enabledOverride: null);
    }

    private async void CgLogoFileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_cgUpdatingUi || !_rpc.IsConnected) return;
        if (CgLogoFileCombo.SelectedItem is not LogoFileDto item) return;
        _ctrlLog.Info("Operator", $"Logo seçildi: {item.FileName}");
        await SendLogoUpdateAsync(filePathOverride: item.FileName, enabledOverride: null);
    }

    private async void QuickLogoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgLogoOn;
        string? file = (CgLogoFileCombo.SelectedItem as LogoFileDto)?.FileName;
        if (next && string.IsNullOrEmpty(file))
        {
            file = "Semerkand_Tv_Logo_Corner_Hd.mov";
        }
        _ctrlLog.Info("Operator", next ? $"LOGO YAYINA VERİLDİ ({file})" : "LOGO YAYINDAN ALINDI");
        await SendLogoUpdateAsync(filePathOverride: file, enabledOverride: next);
    }

    private async void ApplyLogoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        string? file = (CgLogoFileCombo.SelectedItem as LogoFileDto)?.FileName;
        await SendLogoUpdateAsync(filePathOverride: file, enabledOverride: null);
    }

    private async Task SendLogoUpdateAsync(string? filePathOverride, bool? enabledOverride)
    {
        int.TryParse(CgLogoOffsetXBox.Text.Trim(), out int ox);
        int.TryParse(CgLogoOffsetYBox.Text.Trim(), out int oy);
        if (!double.TryParse(CgLogoOpacityBox.Text.Trim(), out double opPct)) opPct = 100.0;
        if (!int.TryParse(CgLogoFadeBox.Text.Trim(), out int fadeMs)) fadeMs = 400;

        var payload = new Dictionary<string, object>
        {
            ["logo_directory"] = CgLogoDirBox.Text.Trim(),
            ["offset_x"] = ox,
            ["offset_y"] = oy,
            ["opacity"] = Math.Clamp(opPct / 100.0, 0.0, 1.0),
            ["fade_ms"] = Math.Clamp(fadeMs, 0, 5000)
        };
        if (!string.IsNullOrEmpty(filePathOverride)) payload["file_path"] = filePathOverride;
        if (enabledOverride.HasValue) payload["enabled"] = enabledOverride.Value;

        var resp = await _rpc.CallAsync("graphics.set_logo", payload);
        if (!resp.Ok)
            _ctrlLog.Error("Operator", "Logo hatası: " + resp.Error);
        RefreshVisibleLogs();
    }

    private async void ClockCornerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string coords) return;
        var parts = coords.Split(',');
        if (parts.Length == 2)
        {
            CgClockXBox.Text = parts[0];
            CgClockYBox.Text = parts[1];
            if (_rpc.IsConnected) await SendClockUpdateAsync(enabledOverride: null);
        }
    }

    private async void QuickClockBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgClockOn;
        _ctrlLog.Info("Operator", next ? "SAAT YAYINA VERİLDİ" : "SAAT YAYINDAN ALINDI");
        await SendClockUpdateAsync(enabledOverride: next);
    }

    private async void ApplyClockBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        _ctrlLog.Info("Operator", $"Saat güncellendi: pos={CgClockXBox.Text},{CgClockYBox.Text} font={CgClockFontCombo.Text} {CgClockSizeBox.Text}px");
        await SendClockUpdateAsync(enabledOverride: null);
    }

    private async Task SendClockUpdateAsync(bool? enabledOverride)
    {
        if (!int.TryParse(CgClockXBox.Text.Trim(), out int x)) x = 1660;
        if (!int.TryParse(CgClockYBox.Text.Trim(), out int y)) y = 960;
        if (!int.TryParse(CgClockSizeBox.Text.Trim(), out int sz)) sz = 44;
        string font = string.IsNullOrWhiteSpace(CgClockFontCombo.Text) ? "Segoe UI" : CgClockFontCombo.Text.Trim();
        string fmt = (CgClockFormatCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "HH:mm:ss";
        string color = string.IsNullOrWhiteSpace(CgClockColorBox.Text) ? "#FFFFFF" : CgClockColorBox.Text.Trim();

        var payload = new Dictionary<string, object>
        {
            ["x"] = x,
            ["y"] = y,
            ["font_family"] = font,
            ["font_size"] = Math.Clamp(sz, 14, 200),
            ["bold"] = CgClockBoldCheck.IsChecked == true,
            ["format"] = fmt,
            ["text_color"] = color,
            ["box_enabled"] = CgClockBoxCheck.IsChecked == true,
            ["shadow_enabled"] = CgClockShadowCheck.IsChecked == true
        };
        if (enabledOverride.HasValue) payload["enabled"] = enabledOverride.Value;

        var resp = await _rpc.CallAsync("graphics.set_clock", payload);
        if (!resp.Ok)
            _ctrlLog.Error("Operator", "Saat hatası: " + resp.Error);
        RefreshVisibleLogs();
    }

    private async void QuickHtmlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgHtmlOn;
        string url = CgHtmlUrlBox.Text.Trim();
        if (next && string.IsNullOrEmpty(url))
        {
            MessageBox.Show("Lütfen önce '🎨 Grafik / CG' sekmesinden İmsakiye HTML dosya yolunu veya URL adresini girin.",
                "HTML Adresi Boş", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ctrlLog.Info("Operator", next ? $"İMSAKİYE YAYINA VERİLDİ ({url})" : "İMSAKİYE YAYINDAN ALINDI");
        await SendHtmlUpdateAsync(enabledOverride: next, forceReload: false);
    }

    private async void ApplyHtmlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        _ctrlLog.Info("Operator", $"HTML/İmsakiye adresi güncellendi: {CgHtmlUrlBox.Text.Trim()}");
        await SendHtmlUpdateAsync(enabledOverride: null, forceReload: true);
    }

    private async void ReloadHtmlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        _ctrlLog.Info("Operator", "HTML/İmsakiye yenilendi (Reload).");
        var resp = await _rpc.CallAsync("graphics.reload_html");
        if (!resp.Ok)
            _ctrlLog.Error("Operator", "HTML yenileme hatası: " + resp.Error);
        RefreshVisibleLogs();
    }

    private async Task SendHtmlUpdateAsync(bool? enabledOverride, bool forceReload)
    {
        if (!double.TryParse(CgHtmlOpacityBox.Text.Trim(), out double opPct)) opPct = 100.0;
        if (!int.TryParse(CgHtmlFadeBox.Text.Trim(), out int fadeMs)) fadeMs = 400;

        var payload = new Dictionary<string, object>
        {
            ["url"] = CgHtmlUrlBox.Text.Trim(),
            ["opacity"] = Math.Clamp(opPct / 100.0, 0.0, 1.0),
            ["fade_ms"] = Math.Clamp(fadeMs, 0, 5000),
            ["reload"] = forceReload
        };
        if (enabledOverride.HasValue) payload["enabled"] = enabledOverride.Value;

        var resp = await _rpc.CallAsync("graphics.set_html", payload);
        if (!resp.Ok)
        {
            _ctrlLog.Error("Operator", "HTML overlay hatası: " + resp.Error);
            MessageBox.Show(resp.Error, "HTML Overlay Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshVisibleLogs();
    }

    // --- BANT REKLAMLAR (D:\Logo\banners) ---

    private async Task RefreshBannerFilesInternalAsync(string directory, string? selectFile = null)
    {
        var resp = await _rpc.CallAsync("graphics.list_banners", new { directory });
        if (!resp.Ok || !resp.Result.TryGetProperty("files", out var filesEl)) return;
        var list = JsonSerializer.Deserialize<List<LogoFileDto>>(filesEl.GetRawText()) ?? new();
        _bannerFiles.Clear();
        foreach (var f in list) _bannerFiles.Add(f);

        if (!string.IsNullOrEmpty(selectFile))
        {
            string target = Path.GetFileName(selectFile);
            var match = _bannerFiles.FirstOrDefault(x =>
                x.FileName.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                x.FullPath.Equals(selectFile, StringComparison.OrdinalIgnoreCase));
            if (match != null) CgBannerFileCombo.SelectedItem = match;
        }
        else if (_bannerFiles.Count > 0 && CgBannerFileCombo.SelectedItem == null)
        {
            CgBannerFileCombo.SelectedIndex = 0;
        }
    }

    private async void RefreshBannersBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        string dir = CgBannerDirBox.Text.Trim();
        await RefreshBannerFilesInternalAsync(dir, (CgBannerFileCombo.SelectedItem as LogoFileDto)?.FileName);
    }

    private async void QuickBannerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgBannerOn;
        string? file = (CgBannerFileCombo.SelectedItem as LogoFileDto)?.FileName;
        if (next && string.IsNullOrEmpty(file))
        {
            MessageBox.Show("Lütfen önce '🎨 Grafik / CG' sekmesinden bir bant reklam dosyası seçin.",
                "Bant Reklam Seçilmedi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ctrlLog.Info("Operator", next ? $"BANT REKLAM YAYINA VERİLDİ ({file})" : "BANT REKLAM YAYINDAN ALINDI");
        await SendBannerUpdateAsync(enabledOverride: next, restart: next);
    }

    private async void PlayBannerOnceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        string? file = (CgBannerFileCombo.SelectedItem as LogoFileDto)?.FileName;
        if (string.IsNullOrEmpty(file))
        {
            MessageBox.Show("Lütfen bir bant reklam dosyası seçin.", "Bant Reklam", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ctrlLog.Info("Operator", $"BANT REKLAM BAŞTAN VERİLDİ ({file})");
        await SendBannerUpdateAsync(enabledOverride: true, restart: true);
    }

    private async Task SendBannerUpdateAsync(bool? enabledOverride, bool restart)
    {
        int.TryParse(CgBannerOffsetXBox.Text.Trim(), out int ox);
        int.TryParse(CgBannerOffsetYBox.Text.Trim(), out int oy);
        if (!double.TryParse(CgBannerOpacityBox.Text.Trim(), out double opPct)) opPct = 100.0;
        string? file = (CgBannerFileCombo.SelectedItem as LogoFileDto)?.FileName;

        var payload = new Dictionary<string, object>
        {
            ["banner_directory"] = CgBannerDirBox.Text.Trim(),
            ["loop"] = CgBannerLoopCheck.IsChecked == true,
            ["offset_x"] = ox,
            ["offset_y"] = oy,
            ["opacity"] = Math.Clamp(opPct / 100.0, 0.0, 1.0),
            ["restart"] = restart
        };
        if (!string.IsNullOrEmpty(file)) payload["file_path"] = file;
        if (enabledOverride.HasValue) payload["enabled"] = enabledOverride.Value;

        var resp = await _rpc.CallAsync("graphics.set_banner", payload);
        if (!resp.Ok)
            _ctrlLog.Error("Operator", "Bant reklam hatası: " + resp.Error);
        RefreshVisibleLogs();
    }

    // --- ALTYAZI / KAYAN YAZI (KJ BANT) ---

    private async void SubtitleThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string pair) return;
        var parts = pair.Split('|');
        if (parts.Length == 2)
        {
            CgSubtitleBgColorBox.Text = parts[0];
            CgSubtitleTextColorBox.Text = parts[1];
            if (_rpc.IsConnected && _cgSubtitleOn)
                await SendSubtitleUpdateAsync(enabledOverride: null);
        }
    }

    private async void QuickSubtitleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgSubtitleOn;
        if (next && string.IsNullOrWhiteSpace(CgSubtitleTextBox.Text))
        {
            MessageBox.Show("Lütfen önce '🎨 Grafik / CG' sekmesindeki Altyazı alanına metin girin.",
                "Altyazı Boş", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ctrlLog.Info("Operator", next ? "ALTYAZI YAYINA VERİLDİ" : "ALTYAZI YAYINDAN ALINDI");
        await SendSubtitleUpdateAsync(enabledOverride: next);
    }

    private async void ApplySubtitleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        _ctrlLog.Info("Operator", "Altyazı metni/stili güncellendi.");
        await SendSubtitleUpdateAsync(enabledOverride: null);
    }

    private async Task SendSubtitleUpdateAsync(bool? enabledOverride)
    {
        if (!int.TryParse(CgSubtitleSpeedBox.Text.Trim(), out int spd)) spd = 140;
        if (!int.TryParse(CgSubtitleHeightBox.Text.Trim(), out int bh)) bh = 68;
        if (!int.TryParse(CgSubtitleYBox.Text.Trim(), out int y)) y = 985;
        if (!int.TryParse(CgSubtitleSizeBox.Text.Trim(), out int fsz)) fsz = 36;
        if (!double.TryParse(CgSubtitleBgOpacityBox.Text.Trim(), out double bgOp)) bgOp = 95.0;
        string font = string.IsNullOrWhiteSpace(CgSubtitleFontCombo.Text) ? "Segoe UI" : CgSubtitleFontCombo.Text.Trim();
        string bgCol = string.IsNullOrWhiteSpace(CgSubtitleBgColorBox.Text) ? "#FFFFFF" : CgSubtitleBgColorBox.Text.Trim();
        string txtCol = string.IsNullOrWhiteSpace(CgSubtitleTextColorBox.Text) ? "#0F172A" : CgSubtitleTextColorBox.Text.Trim();

        var payload = new Dictionary<string, object>
        {
            ["text"] = CgSubtitleTextBox.Text.Trim(),
            ["scroll_enabled"] = CgSubtitleScrollCheck.IsChecked == true,
            ["scroll_speed"] = Math.Clamp(spd, 20, 600),
            ["bar_height"] = Math.Clamp(bh, 24, 300),
            ["y"] = Math.Clamp(y, 0, 1050),
            ["font_family"] = font,
            ["font_size"] = Math.Clamp(fsz, 14, 160),
            ["bold"] = CgSubtitleBoldCheck.IsChecked == true,
            ["bg_color"] = bgCol,
            ["bg_opacity"] = Math.Clamp(bgOp / 100.0, 0.0, 1.0),
            ["text_color"] = txtCol
        };
        if (enabledOverride.HasValue) payload["enabled"] = enabledOverride.Value;

        var resp = await _rpc.CallAsync("graphics.set_subtitle", payload);
        if (!resp.Ok)
            _ctrlLog.Error("Operator", "Altyazı hatası: " + resp.Error);
        RefreshVisibleLogs();
    }
}
