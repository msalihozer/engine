using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class ChannelDeckControl : UserControl
{
    private readonly string _profileKey;
    private readonly EngineRpcClient _rpc = new();
    private readonly AudioMonitorPlayer _audioMonitor = new();
    private readonly ControllerLogger _ctrlLog = new();
    private readonly ControllerSettings _settings;
    private readonly LiberoMamService _mam;

    public string ProfileKey => _profileKey;
    public bool IsWayChannel => _settings.IsWayChannel;
    public ControllerSettings Settings => _settings;
    public OrchestratorApiService? Orchestrator => _orch;
    public bool IsEngineConnected => _rpc.IsConnected;
    public string ServerClipsDir => _serverClipsDir;
    public double DiskFreeGb { get; private set; }
    public double DiskTotalGb { get; private set; }
    public string TransportState => _lastTransportState;
    public bool IsOnAir => _lastTransportState == "PLAYING" || _liveOverrideActive || _emergencySlateActive;
    public bool IsLiveOnAir => _liveOverrideActive;
    public string ActiveClipTitle { get; private set; } = "--";
    public string RemainingTcText { get; private set; } = "00:00:00.00";
    public string ElapsedTcText { get; private set; } = "00:00:00.00";

    public event Action<ChannelDeckControl>? StatusChanged;
    public event Action<string>? OpenShellPanelRequested;
    public event Action? TransfersUpdatedByDeck;

    private Window? OwnerWindow => Window.GetWindow(this);
    private bool _startedOnce;
    private bool _isShutDown;

    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _clockTimer;

    private readonly ObservableCollection<PlaylistItemDto> _playlist = new();
    private readonly ObservableCollection<MamMediaItemDto> _mamResults = new();
    private readonly ObservableCollection<MamCategoryDto> _mamCategories = new();
    private readonly ObservableCollection<ClipMetadataDto> _filteredLocalClips = new();
    private readonly ObservableCollection<LogoFileDto> _logoFiles = new();
    private readonly ObservableCollection<LogoFileDto> _bannerFiles = new();
    private readonly ObservableCollection<string> _systemFonts = new();
    private readonly ObservableCollection<LogEntryDto> _visibleLogs = new();

    private List<ClipMetadataDto> _allLocalClips = new();
    private List<LogEntryDto> _engineLogsCache = new();
    private string _selectedLogCategory = "ALL";
    private readonly HashSet<string> _openDockedWindows = new();
    private readonly Dictionary<string, Window> _floatingWindows = new();
    private readonly HashSet<string> _markedItemIds = new(StringComparer.OrdinalIgnoreCase);
    private string _activeNextMarkItemId = "";
    private string _nextBreakItemId = "";
    private string _nextProgramItemId = "";
    private bool _settingsUnlocked;
    private double _lastDockWidth = 430;
    private string _searchSource = "MAM";
    private string _serverClipsDir = "D:\\Clips";

    private bool _wasConnected;
    private bool _pollingBusy;
    private bool _bulkPlaylistLoading;
    private string _lastPlaylistFingerprint = "";
    private bool _liveOverrideActive;
    private bool _emergencySlateActive;
    private bool _headphoneActive;
    private bool _cgLogoOn;
    private bool _cgBannerOn;
    private bool _cgSubtitleOn;
    private bool _cgClockOn;
    private bool _cgHtmlOn;
    private bool _cgUpdatingUi;
    private bool _mamLoadedOnce;
    private bool _suppressPlaylistSelectionChanged;

    private int _tickCounter;
    private long _lastClipCurrentFrames;
    private long _lastClipTotalFrames;
    private long _lastClipRemainingFrames;
    private string _lastActiveItemId = "";
    private string _lastCuedItemId = "";
    private string _lastTransportState = "STOPPED";
    private bool _lastGenlockOk;
    private string _lastLogoFileForTheme = "";
    private string _preLiveOverrideLogoFile = "Semerkand_Tv_Logo_Corner_HD.mov";
    private bool _preLiveOverrideLogoEnabled = true;

    public ChannelDeckControl() : this("hd") { }

    public ChannelDeckControl(string profileKey)
    {
        _profileKey = string.Equals(profileKey, "way", StringComparison.OrdinalIgnoreCase) ? "way" : "hd";
        InitializeComponent();

        _settings = ControllerSettings.LoadForProfile(_profileKey);
        _mam = new LiberoMamService(_settings);

        PlaylistGrid.ItemsSource = _playlist;
        MamSearchGrid.ItemsSource = _mamResults;
        SearchCategoryCombo.ItemsSource = _mamCategories;
        LocalClipsGrid.ItemsSource = _filteredLocalClips;
        CgLogoListBox.ItemsSource = _logoFiles;
        CgClockFontCombo.ItemsSource = _systemFonts;
        CgSubtitleFontCombo.ItemsSource = _systemFonts;
        LogsGrid.ItemsSource = _visibleLogs;

        InitializeExtendedPanels();
        InitializeBroadcastAlarmSystem();
        ApplySettingsToUi();
        InitializeDailySyncFeature();
        _ctrlLog.Info("Controller", $"MCR Playout Deck başlatıldı ({_settings.ChannelName} / {_profileKey.ToUpperInvariant()}).");

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _clockTimer.Tick += (_, _) => UpdateWallClockTile();

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _telemetryTimer.Tick += TelemetryTimer_Tick;

        Loaded += async (_, _) => await StartChannelAsync();
    }

    public async Task StartChannelAsync()
    {
        if (_startedOnce) return;
        _startedOnce = true;
        UpdateWallClockTile();
        _clockTimer.Start();
        _telemetryTimer.Start();
        await TryConnectAsync();
        _ = InitMamBackgroundAsync();
        _ = PreloadLatestManifestMetadataInBackgroundAsync();
        if (_settings.AutoCheckOnStartup)
        {
            _ = RunAllSystemChecksAsync();
        }
    }

    public void Shutdown()
    {
        if (_isShutDown) return;
        _isShutDown = true;
        _clockTimer.Stop();
        _telemetryTimer.Stop();
        ShutdownBroadcastAlarmSystem();
        ShutdownExtendedPanels();
        foreach (var w in _floatingWindows.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _orch?.Dispose();
        _audioMonitor.Dispose();
        _rpc.Dispose();
    }

    private void ShowPlaylistLoading(string title, string detail, int done, int total)
    {
        if (PlaylistLoadingOverlay == null) return;
        PlaylistLoadingTitleText.Text = title;
        PlaylistLoadingDetailText.Text = detail;
        PlaylistLoadingProgressBar.IsIndeterminate = total <= 0;
        if (total > 0)
        {
            PlaylistLoadingProgressBar.Value = Math.Clamp((done * 100.0) / total, 0, 100);
            PlaylistLoadingCountText.Text = $"{done} / {total} klip  (%{(int)Math.Round((done * 100.0) / total)})";
        }
        else
        {
            PlaylistLoadingCountText.Text = "Hazırlanıyor...";
        }
        PlaylistLoadingOverlay.Visibility = Visibility.Visible;
    }

    private void UpdatePlaylistLoadingProgress(int done, int total, string detail)
    {
        if (PlaylistLoadingOverlay == null) return;
        PlaylistLoadingDetailText.Text = detail;
        if (total > 0)
        {
            PlaylistLoadingProgressBar.IsIndeterminate = false;
            PlaylistLoadingProgressBar.Value = Math.Clamp((done * 100.0) / total, 0, 100);
            PlaylistLoadingCountText.Text = $"{done} / {total} klip  (%{(int)Math.Round((done * 100.0) / total)})";
        }
    }

    private void HidePlaylistLoading()
    {
        if (PlaylistLoadingOverlay != null)
            PlaylistLoadingOverlay.Visibility = Visibility.Collapsed;
    }

    private void ApplySettingsToUi()
    {
        ChannelTitleText.Text = IsWayChannel ? $"{_settings.ChannelName} (SDI 2)" : $"{_settings.ChannelName} (SDI 1)";
        if (IsWayChannel)
            ChannelTitleText.Foreground = new SolidColorBrush(Color.FromRgb(168, 85, 247)); // Distinct Royal Purple for WAY!
        SetChannelNameBox.Text = _settings.ChannelName;
        SetEngineHostBox.Text = _settings.EngineHost;
        SetEnginePortBox.Text = _settings.EnginePort.ToString();
        SetBackupEngineHostBox.Text = _settings.BackupEngineHost;
        SetBackupEnginePortBox.Text = _settings.BackupEnginePort.ToString();
        if (SetAutoFailoverCheck != null) SetAutoFailoverCheck.IsChecked = _settings.AutoFailoverToBackup;
        SetBackupControllerBox.Text = _settings.BackupControllerUrl;
        SetBackupServiceBox.Text = _settings.BackupServiceUrl;
        SetMamServerBox.Text = _settings.MamServer;
        SetMamDbBox.Text = _settings.MamDatabase;
        SetMamUserBox.Text = _settings.MamUser;
        SetMamPassBox.Text = _settings.MamPassword;
        SetAutoLogoCheck.IsChecked = _settings.AutoAssignLogoByCategory;
        ApplyOrchestratorSettingsToUi();
        ApplyLanguage();
    }

    // =========================================================================
    // RIGHT DOCKABLE & FLOATABLE TOOL WINDOWS (DEFAULT ALL CLOSED + ADMIN LOCK)
    // =========================================================================

    private (Border Card, ContentControl Host, FrameworkElement Body, Button RailBtn, string Title, double FloatW, double FloatH) GetToolWindowParts(string key) => key switch
    {
        "DAILYSYNC"  => (WinDailySync, HostDailySync, BodyDailySync, RailDailySyncBtn, "📅 Günlük Yayın Listesi", 580, 740),
        "LOGO"       => (WinLogo, HostLogo, BodyLogo, RailLogoBtn, "🖼 Köşe Logoları", 440, 480),
        "BANNER"     => (WinBanner, HostBanner, BodyBanner, RailBannerBtn, "📢 Bant Reklamlar", 480, 660),
        "SUBTITLE"   => (WinSubtitle, HostSubtitle, BodySubtitle, RailSubtitleBtn, "💬 Altyazı / Kayan Yazı (KJ)", 460, 500),
        "SEARCH"     => (WinSearch, HostSearch, BodySearch, RailSearchBtn, "🔍 Medya Arama (MAM • Yayın Arşivi • Disk)", 560, 680),
        "CLOCK"      => (WinClock, HostClock, BodyClock, RailClockBtn, "🕐 Canlı Saat", 440, 540),
        "IMSAKIYE"   => (WinImsakiye, HostImsakiye, BodyImsakiye, RailImsakiyeBtn, "🕌 İmsakiye / HTML Overlay (CEF)", 460, 520),
        "CLIPPLAYER" => (WinClipPlayer, HostClipPlayer, BodyClipPlayer, RailClipPlayerBtn, "🎬 Klip Ön İzleme & Trim (In / Out)", 820, 680),
        "PROPERTIES" => (WinProperties, HostProperties, BodyProperties, RailPropsBtn, "📋 Klip Özellikleri", 450, 420),
        "SETTINGS"   => (WinSettings, HostSettings, BodySettings, RailSettingsBtn, "🔓 Yönetici Ayarları", 560, 700),
        _            => (WinLogo, HostLogo, BodyLogo, RailLogoBtn, "Panel", 420, 380)
    };

    private async void RailPanelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;

        // Shared global panels live in the Shell window (single unified Transfer & Disk panels for HD + WAY!)
        if (key is "TRANSFERS" or "DISK")
        {
            OpenShellPanelRequested?.Invoke(key);
            return;
        }

        // If already floating as standalone window, focus or close it
        if (_floatingWindows.TryGetValue(key, out var floatWin))
        {
            floatWin.Activate();
            return;
        }

        // Toggle docked window off if already open
        if (_openDockedWindows.Contains(key))
        {
            CloseToolWindow(key);
            return;
        }

        await OpenToolWindowAsync(key);
    }

    private void CloseToolWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string key)
            CloseToolWindow(key);
    }

    private void FloatToolWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;
        if (_floatingWindows.ContainsKey(key)) return;

        var parts = GetToolWindowParts(key);
        parts.Host.Content = null;
        parts.Card.Visibility = Visibility.Collapsed;
        _openDockedWindows.Remove(key);
        UpdateRightDockVisibility();

        var res = Application.Current.Resources;
        var wrapper = new Border
        {
            Background = (Brush)res["BgCard"],
            Padding = new Thickness(4),
            Child = parts.Body
        };

        var win = new Window
        {
            Title = parts.Title,
            Width = parts.FloatW,
            Height = parts.FloatH,
            MinWidth = 340,
            MinHeight = 220,
            Owner = OwnerWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = key == "CLIPPLAYER" ? WindowStyle.SingleBorderWindow : WindowStyle.ToolWindow,
            ResizeMode = ResizeMode.CanResize,
            Background = (Brush)res["BgCard"],
            Foreground = (Brush)res["TextPrimary"],
            Content = wrapper
        };

        win.Closed += (_, _) =>
        {
            wrapper.Child = null;
            parts.Host.Content = parts.Body;
            _floatingWindows.Remove(key);
            if (key == "SETTINGS") _settingsUnlocked = false;
            if (key == "CLIPPLAYER")
            {
                ClipPlayerCtrl.IsPoppedOut = false;
                ClipPlayerCtrl.StopPlayback();
            }
            RefreshRailHighlights();
        };

        _floatingWindows[key] = win;
        RefreshRailHighlights();
        win.Show();
        if (key == "CLIPPLAYER")
        {
            ClipPlayerCtrl.IsPoppedOut = true;
        }
    }

    private async Task OpenToolWindowAsync(string key, bool autoLoadSelection = true)
    {
        if (key is "TRANSFERS" or "DISK")
        {
            OpenShellPanelRequested?.Invoke(key);
            return;
        }

        // Admin password authentication required for Settings!
        if (key == "SETTINGS" && !_settingsUnlocked)
        {
            var dlg = new AdminLoginDialog { Owner = OwnerWindow };
            if (dlg.ShowDialog() != true)
            {
                _ctrlLog.Warn("Security", "Ayarlar yönetici girişi iptal edildi veya başarısız.");
                return;
            }
            _settingsUnlocked = true;
            _ctrlLog.Info("Security", "Yönetici girişi doğrulandı (admin) — Ayarlar açıldı.");
        }

        if (_floatingWindows.TryGetValue(key, out var fw))
        {
            fw.Activate();
            return;
        }

        var parts = GetToolWindowParts(key);
        parts.Card.Visibility = Visibility.Visible;
        _openDockedWindows.Add(key);
        UpdateRightDockVisibility();
        RefreshRailHighlights();

        if (key == "SEARCH")
        {
            if (!_mamLoadedOnce)
            {
                await InitMamBackgroundAsync();
            }
            if (_searchSource == "LOCAL" && _allLocalClips.Count == 0 && _rpc.IsConnected)
                await RefreshLocalClipsAsync(false);
            else if (_searchSource == "ARCHIVE" && _archiveSearch.CachedCount == 0)
                await RunArchiveSearchAsync(false);
            else if (_searchSource == "MAM" && string.IsNullOrWhiteSpace(SearchQueryBox.Text))
            {
                _mamResults.Clear();
                SearchStatusText.Text = "Aramak için klip adı, dosya adı veya ID yazın...";
            }
        }
        else if (key == "PROPERTIES")
        {
            PopulateSelectedItemProperties();
        }
        else if (key == "CLIPPLAYER" && autoLoadSelection)
        {
            if (PlaylistGrid.SelectedItem is PlaylistItemDto sel)
            {
                _ = LoadPlaylistItemIntoPlayerAsync(sel, autoPlay: false);
            }
        }
        else if (key == "DAILYSYNC")
        {
            await RunAllSystemChecksAsync();
            await RefreshDailyTransferStatusesAsync();
            TransfersUpdatedByDeck?.Invoke();
        }
        else if (key == "SETTINGS" && _rpc.IsConnected)
        {
            await RefreshHardwareConfigAsync();
            await RefreshEngineConfigAsync();
            await RefreshLogsAsync();
        }
    }

    public async Task OpenEngineSettingsTabAsync()
    {
        _settingsUnlocked = true; // Direct launch via Engine Settings shortcut
        await OpenToolWindowAsync("SETTINGS");
        if (BodySettings != null && TabEngineSettings != null)
            BodySettings.SelectedItem = TabEngineSettings;
        if (_rpc.IsConnected)
            await RefreshEngineConfigAsync();
    }

    private void CloseToolWindow(string key)
    {
        var parts = GetToolWindowParts(key);
        parts.Card.Visibility = Visibility.Collapsed;
        _openDockedWindows.Remove(key);
        if (key == "SETTINGS") _settingsUnlocked = false;
        if (key == "CLIPPLAYER") ClipPlayerCtrl.StopPlayback();
        UpdateRightDockVisibility();
        RefreshRailHighlights();
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        bool showSubtitle = w >= 1180;
        if (HeaderBrandSubtitle != null)
            HeaderBrandSubtitle.Visibility = showSubtitle ? Visibility.Visible : Visibility.Collapsed;
        if (HeaderBrandSubtitleSep != null)
            HeaderBrandSubtitleSep.Visibility = showSubtitle ? Visibility.Visible : Visibility.Collapsed;

        // Keep Right Dock clamped so Far-Right Rail (68px) and Main Playout Deck NEVER get pushed off-screen!
        if (_openDockedWindows.Count > 0 && w > 500)
        {
            double minDeck = Math.Max(380, w * 0.50);
            double maxDock = Math.Max(290, w - 74 - minDeck);
            double desired = RightDockColumn.Width.Value > 100 ? RightDockColumn.Width.Value : _lastDockWidth;
            double clamped = Math.Clamp(Math.Min(desired, maxDock), 290, Math.Max(290, maxDock));
            if (Math.Abs(RightDockColumn.Width.Value - clamped) > 2)
                RightDockColumn.Width = new GridLength(clamped);
        }
    }

    private void UpdateRightDockVisibility()
    {
        bool anyOpen = _openDockedWindows.Count > 0;
        if (anyOpen)
        {
            RightDockBorder.Visibility = Visibility.Visible;
            RightDockSplitter.Visibility = Visibility.Visible;
            double w = ActualWidth > 0 ? ActualWidth : Width;
            double minDeck = Math.Max(380, w * 0.50);
            double maxDock = Math.Max(290, w - 74 - minDeck);
            double target = Math.Clamp(_lastDockWidth, 290, Math.Max(290, maxDock));
            if (RightDockColumn.Width.Value < 100 || RightDockColumn.Width.Value > maxDock)
                RightDockColumn.Width = new GridLength(target);
        }
        else
        {
            if (RightDockColumn.Width.Value >= 150)
                _lastDockWidth = RightDockColumn.Width.Value;
            RightDockBorder.Visibility = Visibility.Collapsed;
            RightDockSplitter.Visibility = Visibility.Collapsed;
            RightDockColumn.Width = new GridLength(0);
        }
    }

    private bool IsToolWindowOpen(string key) =>
        _openDockedWindows.Contains(key) || _floatingWindows.ContainsKey(key);

    private void RefreshRailHighlights()
    {
        var keys = new[] { "DAILYSYNC", "LOGO", "BANNER", "SUBTITLE", "SEARCH", "CLOCK", "IMSAKIYE", "CLIPPLAYER", "PROPERTIES", "SETTINGS" };
        bool light = IsLightTheme;
        var activeBg = light
            ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
            : new SolidColorBrush(Color.FromRgb(29, 78, 216));
        var activeBorder = light
            ? new SolidColorBrush(Color.FromRgb(96, 165, 250))
            : new SolidColorBrush(Color.FromRgb(96, 165, 250));
        var activeFg = Brushes.White;
        var mutedFg = light
            ? new SolidColorBrush(Color.FromRgb(64, 78, 96))
            : new SolidColorBrush(Color.FromRgb(148, 163, 184));

        foreach (var k in keys)
        {
            var btn = GetToolWindowParts(k).RailBtn;
            bool on = IsToolWindowOpen(k);
            btn.Background = on ? activeBg : Brushes.Transparent;
            btn.BorderBrush = on ? activeBorder : Brushes.Transparent;
            btn.Foreground = on ? activeFg : mutedFg;
        }
    }

    // =========================================================================
    // ENGINE CONNECTION & TELEMETRY LOOP (NO VIDEO PREVIEW STREAM — ZERO DELAY!)
    // =========================================================================

    private async Task TryConnectAsync()
    {
        bool ok = await ConnectToTargetEngineAsync(_settings.EngineHost, _settings.EnginePort, isBackup: false, allowAutoResume: _snapHasState);
        if (!ok)
        {
            _activeEngineHost = _settings.EngineHost;
            _activeEnginePort = _settings.EnginePort;
            _isOnBackupEngine = false;
            UpdateConnectionIndicator(false);
            _ctrlLog.Warn("Connection", $"Engine bağlantısı kurulamadı: {_settings.EngineHost}:{_settings.EnginePort} — otomatik yeniden bağlanma aktif.");
            RefreshVisibleLogs();
        }
    }

    private void UpdateConnectionIndicator(bool connected)
    {
        if (_wasConnected && !connected)
        {
            _ctrlLog.Error("Connection", $"Engine bağlantısı koptu ({ActiveEngineHost}:{ActiveEnginePort})! Otomatik kurtarma başlatıldı.");
            RefreshVisibleLogs();
        }
        _wasConnected = connected;
        if (!connected) StatusChanged?.Invoke(this);
        ConnectionDot.Background = connected
            ? (_isOnBackupEngine
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : new SolidColorBrush(Color.FromRgb(0, 230, 118)))
            : new SolidColorBrush(Color.FromRgb(229, 57, 53));
        TopConnectionLabel.Text = connected
            ? (_isOnBackupEngine
                ? $"⚡ YEDEK BAĞLI ({ActiveEngineHost}:{ActiveEnginePort} • SDI {_settings.SdiOutputChannel})"
                : $"BAĞLI ({ActiveEngineHost}:{ActiveEnginePort} • SDI {_settings.SdiOutputChannel})")
            : (_reconnectAttemptCount > 0
                ? $"YENİDEN BAĞLANIYOR (#{_reconnectAttemptCount} • {ActiveEngineHost})"
                : $"OFFLINE ({ActiveEngineHost}:{ActiveEnginePort})");
        TopConnectionLabel.Foreground = connected
            ? (_isOnBackupEngine ? ThemeWarnBrush : ThemeOkBrush)
            : ThemeErrBrush;
        if (!connected) UpdateBroadcastAlarmOffline();
    }

    private void UpdateWallClockTile()
    {
        var now = DateTime.Now;
        TileCurrentTimeText.Text = now.ToString("HH:mm:ss");
        TileCurrentDateText.Text = now.ToString("d.M.yyyy");
    }

    private async void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        if (_pollingBusy || _bulkPlaylistLoading) return;
        _pollingBusy = true;
        try
        {
            if (!_rpc.IsConnected)
            {
                UpdateConnectionIndicator(false);
                await HandleDisconnectedTickAsync();
                return;
            }

            var resp = await _rpc.CallAsync("system.get_status");
            if (!resp.Ok)
            {
                UpdateConnectionIndicator(false);
                await HandleDisconnectedTickAsync();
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
            if (_tickCounter % 10 == 0 && IsToolWindowOpen("SETTINGS"))
            {
                await RefreshLogsAsync();
            }
            if (_tickCounter % 15 == 0 && _dailyAllRows.Count > 0)
            {
                await RefreshDailyTransferStatusesAsync();
            }
            if (_tickCounter % 50 == 0 && _orch != null && _orch.IsConfigured)
            {
                _ = _orch.SendControllerHeartbeatAsync(_rpc.IsConnected);
            }
        }
        finally
        {
            _pollingBusy = false;
        }
    }

    private static string FramesToDotTc(long frames)
    {
        if (frames < 0) frames = 0;
        long ff = frames % 25;
        long totalSec = frames / 25;
        long ss = totalSec % 60;
        long mm = (totalSec / 60) % 60;
        long hh = totalSec / 3600;
        return $"{hh:D2}:{mm:D2}:{ss:D2}.{ff:D2}";
    }

    private static string FramesToHms(long frames)
    {
        if (frames < 0) frames = 0;
        long totalSec = frames / 25;
        long ss = totalSec % 60;
        long mm = (totalSec / 60) % 60;
        long hh = totalSec / 3600;
        return $"{hh:D2}:{mm:D2}:{ss:D2}";
    }

    private void ApplyStatus(EngineStatusDto st)
    {
        if (!string.IsNullOrEmpty(st.ClipsDirectory)) _serverClipsDir = st.ClipsDirectory;
        if (st.System != null)
        {
            if (st.System.ClipsDiskFreeGb > 0) DiskFreeGb = st.System.ClipsDiskFreeGb;
            else if (st.System.ClipsDiskFreeBytes > 0) DiskFreeGb = st.System.ClipsDiskFreeBytes / (1024.0 * 1024.0 * 1024.0);
            if (st.System.ClipsDiskTotalBytes > 0) DiskTotalGb = st.System.ClipsDiskTotalBytes / (1024.0 * 1024.0 * 1024.0);
        }

        CapturePlaybackSnapshot(st);

        _liveOverrideActive = st.LiveOverride;
        _emergencySlateActive = st.EmergencySlate;
        _lastClipCurrentFrames = st.ClipCurrentFrame;
        _lastClipTotalFrames = st.ClipTotalFrames;
        _lastClipRemainingFrames = st.ClipRemainingFrames;
        _lastActiveItemId = st.ActiveItemId;
        _lastCuedItemId = st.CuedItemId;
        _lastTransportState = st.TransportState;

        // Top Tally Badge
        if (st.EmergencySlate)
        {
            TopTallyBadge.Background = new SolidColorBrush(Color.FromRgb(185, 28, 28)); // Broadcast Tally Red
            TopTallyText.Text = "ACİL DURUM (SLATE)";
        }
        else if (st.LiveOverride || st.ActiveSource == "LIVE_SDI")
        {
            TopTallyBadge.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38)); // Broadcast Tally Red
            TopTallyText.Text = "● CANLI YAYIN (LIVE SDI)";
        }
        else if (st.TransportState == "PLAYING")
        {
            TopTallyBadge.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74)); // Broadcast Green
            TopTallyText.Text = "● YAYINDA (ON AIR)";
        }
        else if (st.TransportState == "PAUSED")
        {
            TopTallyBadge.Background = new SolidColorBrush(Color.FromRgb(217, 119, 6)); // Broadcast Amber
            TopTallyText.Text = "DURAKLATILDI (HOLD)";
        }
        else
        {
            TopTallyBadge.Background = new SolidColorBrush(Color.FromRgb(63, 71, 84));
            TopTallyText.Text = "HAZIR (STANDBY)";
        }

        // Reference / Genlock compact badge
        string refSrc = string.IsNullOrEmpty(st.Hardware.ReferenceSourceActive) ? "Ref" : st.Hardware.ReferenceSourceActive;
        string refFmt = string.IsNullOrEmpty(st.Hardware.ReferenceFormat) ? "--" : st.Hardware.ReferenceFormat;
        bool refOk = st.Hardware.GenlockLocked && st.Hardware.ReferenceRateMatch;
        _lastGenlockOk = refOk;
        TopGenlockText.Text = $"REF: {refSrc} ({refFmt}) {(refOk ? "✓" : "⚠")}";
        TopGenlockText.Foreground = refOk ? ThemeOkBrush : ThemeErrBrush;

        // TILE 1: ELAPSED (HH:MM:SS.FF in bright green + progress bar + Hero ON-AIR card)
        if (!string.IsNullOrEmpty(_resumedClipItemId) &&
            (!string.Equals(st.ActiveItemId, _resumedClipItemId, StringComparison.OrdinalIgnoreCase) ||
             st.TransportState == "STOPPED"))
        {
            _resumedClipItemId = "";
            _resumedClipBaseOffsetFrames = 0;
        }
        long resumeOffset = (!string.IsNullOrEmpty(_resumedClipItemId) &&
                             string.Equals(st.ActiveItemId, _resumedClipItemId, StringComparison.OrdinalIgnoreCase))
            ? _resumedClipBaseOffsetFrames
            : 0;
        long displayElapsedFrames = st.ClipCurrentFrame + resumeOffset;
        long displayTotalFrames = st.ClipTotalFrames + resumeOffset;

        string elapsedStr = FramesToDotTc(displayElapsedFrames);
        ElapsedTcText = elapsedStr;
        ActiveClipTitle = string.IsNullOrEmpty(st.ActiveItemTitle) ? st.ActiveSource : st.ActiveItemTitle;
        TileElapsedText.Text = elapsedStr;
        HeroElapsedTimeText.Text = elapsedStr;
        TileElapsedClipText.Text = ActiveClipTitle;
        double pct = displayTotalFrames > 0
            ? Math.Clamp(100.0 * displayElapsedFrames / displayTotalFrames, 0.0, 100.0)
            : 0.0;
        TileElapsedProgress.Value = pct;
        HeroElapsedProgress.Value = pct;

        // TILE 2: REMAINING (Warm Gold-Amber default matching mockup -> Vivid Red <10s)
        string remStr = FramesToDotTc(st.ClipRemainingFrames);
        RemainingTcText = remStr;
        TileRemainingText.Text = remStr;
        HeroRemainingTimeText.Text = remStr;
        StatusChanged?.Invoke(this);
        TileNextClipText.Text = string.IsNullOrEmpty(st.CuedItemTitle) ? "--" : st.CuedItemTitle;
        double remSec = st.ClipRemainingFrames / 25.0;
        if (st.TransportState == "PLAYING" && st.ClipTotalFrames > 0 && remSec <= 10.0)
            TileRemainingText.Foreground = IsLightTheme
                ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
                : new SolidColorBrush(Color.FromRgb(255, 68, 68));
        else
            TileRemainingText.Foreground = IsLightTheme
                ? new SolidColorBrush(Color.FromRgb(180, 83, 9))
                : new SolidColorBrush(Color.FromRgb(251, 191, 36));
        HeroRemainingTimeText.Foreground = TileRemainingText.Foreground;

        // Live & Emergency Slate descriptive toggle labels + vivid ON-AIR highlights
        LiveOverrideBtn.Content = _liveOverrideActive
            ? (IsEnglish ? "🔴 LIVE — EXIT" : "🔴 Canlı — Çık")
            : (IsEnglish ? "🔴 Live (SDI)" : "🔴 Canlı (SDI)");
        LiveOverrideBtn.Background = _liveOverrideActive
            ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
            : new LinearGradientBrush(Color.FromRgb(220, 38, 38), Color.FromRgb(153, 27, 27), 90);
        LiveOverrideBtn.BorderBrush = _liveOverrideActive
            ? new SolidColorBrush(Color.FromRgb(254, 202, 202))
            : new SolidColorBrush(Color.FromRgb(248, 113, 113));

        EmergencySlateBtn.Content = _emergencySlateActive
            ? (IsEnglish ? "🚨 SLATE — OFF" : "🚨 Acil — Kapat")
            : (IsEnglish ? "🚨 Emergency" : "🚨 Acil (Intro)");
        EmergencySlateBtn.Background = _emergencySlateActive
            ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
            : new LinearGradientBrush(Color.FromRgb(234, 88, 12), Color.FromRgb(194, 65, 12), 90);
        EmergencySlateBtn.BorderBrush = _emergencySlateActive
            ? new SolidColorBrush(Color.FromRgb(254, 202, 202))
            : new SolidColorBrush(Color.FromRgb(251, 146, 60));

        if (st.Graphics != null) UpdateCgTallyButtons(st.Graphics);
        UpdateProgramMonitorTelemetry(st);
        UpdateBroadcastAlarmState(st);

        // Bottom Telemetry & Settings Live KPI Cards
        var sys = st.System ?? new SystemMetricsDto();
        var up = TimeSpan.FromSeconds(Math.Max(0, sys.UptimeSeconds));
        BottomStatusRight.Text =
            $"HW: {st.Hardware.DeviceName} | BUF: {st.PlayoutBufferDepth}/{st.PlayoutBufferCapacity} | " +
            $"DROP: {st.Hardware.OutputDroppedFrames} (DMA:{st.Hardware.OutputBadXfers}) | AUD: {st.AudioShortfallFrames} | " +
            $"CPU: {sys.ProcessCpuPercent:F1}% | RAM: {sys.ProcessRamMb:F0} MB | UP: {up:hh\\:mm\\:ss}";

        KpiFramesText.Text = $"{st.TotalProgramFrames:N0} (Geçiş: {st.GaplessSwitches})";
        KpiDropsText.Text = $"{st.Hardware.OutputDroppedFrames} / {st.Hardware.OutputBadXfers} / {st.UnderrunFrames}";
        KpiAudioDecodeText.Text = $"{st.AudioShortfallFrames} • {st.AvgDecodeMs:F1} ms";
        KpiSysText.Text = $"{sys.ProcessCpuPercent:F1}% • {sys.ProcessRamMb:F0} MB • {st.FramePoolInUse}/{st.FramePoolCapacity}";

        HealthSummaryText.Text =
            $"Ref: {refSrc} ({refFmt}, Kopma:{st.Hardware.GenlockUnlockEvents}) | CG: {st.Graphics?.CompositeMs:F2}ms | Pool Ovf: {st.FramePoolOverflows} | UP: {up:dd\\.hh\\:mm\\:ss}";

        RecalculateRundownTilesAndStartTimes();
    }

    private void TileBreakCard_Click(object sender, MouseButtonEventArgs e)
    {
        ScrollAndSelectPlaylistItemById(_nextBreakItemId);
    }

    private void TileProgramCard_Click(object sender, MouseButtonEventArgs e)
    {
        ScrollAndSelectPlaylistItemById(_nextProgramItemId);
    }

    private void ScrollAndSelectPlaylistItemById(string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        var target = _playlist.FirstOrDefault(x => x.Id == itemId);
        if (target == null) return;
        PlaylistGrid.SelectedItem = target;
        PlaylistGrid.ScrollIntoView(target);
    }

    private void RecalculateRundownTilesAndStartTimes()
    {
        var now = DateTime.Now;
        int activeIdx = -1;
        for (int i = 0; i < _playlist.Count; i++)
        {
            _playlist[i].RowNumber = i + 1;
            if (_playlist[i].State == "ON_AIR" || (!string.IsNullOrEmpty(_lastActiveItemId) && _playlist[i].Id == _lastActiveItemId))
                activeIdx = i;
        }

        long rundownRemFrames = 0;
        long breakRemFrames = -1;
        PlaylistItemDto? nextBreakItem = null;
        long programRemFrames = -1;
        PlaylistItemDto? nextProgramItem = null;
        long nextMissingFrames = -1;
        long nextWarningFrames = -1;
        long nextMarkFrames = -1;
        PlaylistItemDto? nextMarkItem = null;
        PlaylistItemDto? onAirMarkItem = null;
        int totalUpcomingMarks = 0;
        int missingTotal = 0;
        int warningTotal = 0;

        bool isRunning = _lastTransportState is "PLAYING" or "PAUSED";
        bool activeIsCommercial = isRunning && activeIdx >= 0 && activeIdx < _playlist.Count && _playlist[activeIdx].IsCommercialBreak;
        bool passedCurrentBreak = !activeIsCommercial;
        long cursorFrames = isRunning ? Math.Max(0, _lastClipRemainingFrames) : 0;
        int startIdx = isRunning ? (activeIdx >= 0 ? activeIdx + 1 : 0) : 0;

        for (int i = 0; i < _playlist.Count; i++)
        {
            var it = _playlist[i];
            it.IsMarked = _markedItemIds.Contains(it.Id);
            if (it.FileMissing || it.State == "ERROR") missingTotal++;
            if (it.HasWarning) warningTotal++;

            if (i == activeIdx && it.IsMarked)
                onAirMarkItem = it;

            if (i < startIdx)
            {
                it.StartTimeText = "";
                continue;
            }
            if (!isRunning && it.State == "DONE")
            {
                it.StartTimeText = "";
                continue;
            }

            // Scheduled wall-clock start time for every upcoming row!
            var rowStart = now.AddSeconds(cursorFrames / 25.0);
            it.StartTimeText = rowStart.ToString("HH:mm:ss");

            if (!passedCurrentBreak && !it.IsCommercialBreak)
                passedCurrentBreak = true;

            if (breakRemFrames < 0 && passedCurrentBreak && it.IsCommercialBreak)
            {
                breakRemFrames = cursorFrames;
                nextBreakItem = it;
            }
            if (programRemFrames < 0 && it.IsProgramItem)
            {
                programRemFrames = cursorFrames;
                nextProgramItem = it;
            }
            if (nextMissingFrames < 0 && (it.FileMissing || it.State == "ERROR"))
                nextMissingFrames = cursorFrames;
            if (nextWarningFrames < 0 && it.HasWarning)
                nextWarningFrames = cursorFrames;
            if (it.IsMarked)
            {
                totalUpcomingMarks++;
                if (nextMarkFrames < 0)
                {
                    nextMarkFrames = cursorFrames;
                    nextMarkItem = it;
                }
            }

            cursorFrames += Math.Max(0, it.DurationFrames);
        }

        rundownRemFrames = cursorFrames;

        // TILE 3: Rundown Total
        TileRundownTotalText.Text = FramesToHms(rundownRemFrames);

        // TILE 4: Rundown End (+ Date)
        if (rundownRemFrames > 0)
        {
            var endDt = now.AddSeconds(rundownRemFrames / 25.0);
            TileRundownEndText.Text = endDt.ToString("HH:mm:ss");
            TileRundownEndDateText.Text = endDt.ToString("dd/MM/yyyy");
        }
        else
        {
            TileRundownEndText.Text = "--:--:--";
            TileRundownEndDateText.Text = "--/--/----";
        }

        // TILE 5A: Reklama Kalan + Sıradaki Reklam Adı
        _nextBreakItemId = nextBreakItem?.Id ?? "";
        if (nextBreakItem != null && breakRemFrames >= 0)
        {
            TileBreakRemText.Text = FramesToHms(breakRemFrames);
            TileBreakRemText.Foreground = breakRemFrames <= 60L * 25L
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : (Brush)Application.Current.Resources["TileNeutralFg"];
            string catLbl = string.IsNullOrWhiteSpace(nextBreakItem.Category) ? "Reklam" : nextBreakItem.Category;
            TileBreakNextTitleText.Text = nextBreakItem.NameText;
            TileBreakCard.ToolTip = $"Sıradaki Reklam: {nextBreakItem.NameText}\nKategori: {catLbl}\nPlanlanan Saat: {nextBreakItem.StartTimeText} (Satır #{nextBreakItem.RowNumber})\n(Tıklayınca satıra gider)";
        }
        else
        {
            TileBreakRemText.Text = activeIsCommercial ? "REKLAMDA" : "--:--:--";
            TileBreakRemText.Foreground = activeIsCommercial
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : (Brush)Application.Current.Resources["TileNeutralFg"];
            TileBreakNextTitleText.Text = activeIsCommercial ? "Sonraki reklam kuşağı yok" : "Reklam bulunamadı";
            TileBreakCard.ToolTip = "Akışta sıradaki reklam bulunamadı";
        }

        // TILE 5B: Programa Kalan + Sıradaki Program Adı (Kategoriye göre)
        _nextProgramItemId = nextProgramItem?.Id ?? "";
        if (nextProgramItem != null && programRemFrames >= 0)
        {
            TileProgramRemText.Text = FramesToHms(programRemFrames);
            TileProgramRemText.Foreground = programRemFrames <= 60L * 25L
                ? new SolidColorBrush(Color.FromRgb(56, 189, 248))
                : (Brush)Application.Current.Resources["TileNeutralFg"];
            string progCat = nextProgramItem.Type == "LIVE"
                ? "CANLI"
                : (string.IsNullOrWhiteSpace(nextProgramItem.Category) ? "Program" : nextProgramItem.Category);
            TileProgramNextTitleText.Text = $"{progCat} • {nextProgramItem.NameText}";
            TileProgramCard.ToolTip = $"Sıradaki Program: {nextProgramItem.NameText}\nKategori: {progCat}\nPlanlanan Saat: {nextProgramItem.StartTimeText} (Satır #{nextProgramItem.RowNumber})\n(Tıklayınca satıra gider)";
        }
        else
        {
            TileProgramRemText.Text = "--:--:--";
            TileProgramRemText.Foreground = (Brush)Application.Current.Resources["TileNeutralFg"];
            TileProgramNextTitleText.Text = "Program bulunamadı";
            TileProgramCard.ToolTip = "Akışta sıradaki program bulunamadı";
        }

        // Hero Left-Sidebar ON-AIR & NEXT time-range metadata (exact mockup format: 03:45:43 – 03:50:02 (00:00:19 kaldı))
        if (RundownHeaderDateText != null)
        {
            var trCult = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            RundownHeaderDateText.Text = $"{now.ToString("dd.MM.yyyy (dddd)", trCult)}  ▾";
        }

        PlaylistItemDto? activeRow = activeIdx >= 0 && activeIdx < _playlist.Count ? _playlist[activeIdx] : null;
        if (activeRow != null && isRunning)
        {
            var actEnd = now.AddSeconds(Math.Max(0, _lastClipRemainingFrames) / 25.0);
            HeroActiveCategoryText.Text = $"→ {actEnd:HH:mm:ss}";
        }
        else if (activeRow != null)
        {
            HeroActiveCategoryText.Text = FramesToHms(activeRow.DurationFrames);
        }
        else
        {
            HeroActiveCategoryText.Text = "";
        }

        PlaylistItemDto? nextRow = !string.IsNullOrEmpty(_lastCuedItemId)
            ? _playlist.FirstOrDefault(x => x.Id == _lastCuedItemId)
            : (activeIdx >= 0 && activeIdx + 1 < _playlist.Count ? _playlist[activeIdx + 1] : null);
        if (nextRow != null)
        {
            string ns = !string.IsNullOrWhiteSpace(nextRow.StartTimeText) ? nextRow.StartTimeText : now.AddSeconds(Math.Max(0, _lastClipRemainingFrames) / 25.0).ToString("HH:mm:ss");
            HeroNextCategoryText.Text = $"⏭ {ns}";
            HeroNextDurationText.Text = nextRow.DurationFrames > 0 ? FramesToHms(nextRow.DurationFrames) : "--:--:--";
        }
        else
        {
            HeroNextCategoryText.Text = "";
            HeroNextDurationText.Text = "--:--:--";
        }

        // Conditional Missing & Warning countdown pills (visible only when > 0!)
        TileNextMissingText.Text = nextMissingFrames >= 0 ? FramesToHms(nextMissingFrames) : "--:--:--";
        HeroMissingPill.Visibility = nextMissingFrames >= 0 ? Visibility.Visible : Visibility.Collapsed;

        TileNextWarningText.Text = nextWarningFrames >= 0 ? FramesToHms(nextWarningFrames) : "--:--:--";
        HeroWarningPill.Visibility = nextWarningFrames >= 0 ? Visibility.Visible : Visibility.Collapsed;

        // MARK COUNTDOWN STRIP (LIVE COUNTDOWN TO NEXT MARKED EVENT)
        if (nextMarkItem != null && nextMarkFrames >= 0)
        {
            _activeNextMarkItemId = nextMarkItem.Id;
            MarkCountdownBar.Visibility = Visibility.Visible;
            MarkCountdownTimeText.Text = FramesToHms(nextMarkFrames);
            bool urgent = nextMarkFrames <= 60L * 25L; // < 1 min -> vivid red alert!
            MarkCountdownTimeText.Foreground = urgent
                ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                : (IsLightTheme ? new SolidColorBrush(Color.FromRgb(180, 83, 9)) : new SolidColorBrush(Color.FromRgb(245, 158, 11)));
            MarkCountdownBar.BorderBrush = urgent
                ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                : new SolidColorBrush(Color.FromRgb(217, 119, 6));
            MarkTargetTitleText.Text = $"#{nextMarkItem.RowNumber}  {nextMarkItem.NameText}";
            MarkTargetClockText.Text = $"@ {nextMarkItem.StartTimeText}";
            MarkExtraCountText.Text = totalUpcomingMarks > 1 ? $"(+{totalUpcomingMarks - 1} işaret daha)" : "";
        }
        else if (onAirMarkItem != null)
        {
            _activeNextMarkItemId = onAirMarkItem.Id;
            MarkCountdownBar.Visibility = Visibility.Visible;
            MarkCountdownTimeText.Text = IsEnglish ? "● ON AIR" : "● YAYINDA";
            MarkCountdownTimeText.Foreground = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            MarkCountdownBar.BorderBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            MarkTargetTitleText.Text = $"#{onAirMarkItem.RowNumber}  {onAirMarkItem.NameText}";
            MarkTargetClockText.Text = $"Kalan: {FramesToHms(Math.Max(0, _lastClipRemainingFrames))}";
            MarkExtraCountText.Text = "";
        }
        else
        {
            _activeNextMarkItemId = "";
            MarkCountdownBar.Visibility = Visibility.Collapsed;
        }

        BottomStatusLeft.Text = $"Liste: {_playlist.Count} öğe | Eksik Dosya: {missingTotal} | Uyarı: {warningTotal}";
    }

    private static string BuildPlaylistFingerprint(IList<PlaylistItemDto> items)
    {
        var sb = new System.Text.StringBuilder(items.Count * 48);
        sb.Append(items.Count).Append('|');
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            sb.Append(it.Id).Append(':')
              .Append(it.State).Append(':')
              .Append(it.FileMissing ? '1' : '0').Append(':')
              .Append(it.InFrame).Append(':')
              .Append(it.OutFrame).Append(':')
              .Append(it.DurationFrames).Append(':')
              .Append(it.LogoFile).Append(':')
              .Append(it.Title).Append(':')
              .Append(it.IsMarked ? '1' : '0').Append('|');
        }
        return sb.ToString();
    }

    private async Task RefreshPlaylistAsync(bool forceRebuild = false)
    {
        var resp = await _rpc.CallAsync("playlist.get");
        if (!resp.Ok || !resp.Result.TryGetProperty("items", out var itemsEl)) return;
        var items = JsonSerializer.Deserialize<List<PlaylistItemDto>>(itemsEl.GetRawText()) ?? new();

        var liveIds = new HashSet<string>(items.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        _markedItemIds.RemoveWhere(id => !liveIds.Contains(id));
        foreach (var it in items)
            it.IsMarked = _markedItemIds.Contains(it.Id);

        string fp = BuildPlaylistFingerprint(items);
        bool structureChanged = forceRebuild || fp != _lastPlaylistFingerprint || items.Count != _playlist.Count;
        if (!structureChanged)
        {
            // Avoid tearing down & re-adding 338 DataGrid rows every 600ms when playlist hasn't changed!
            RecalculateRundownTilesAndStartTimes();
            return;
        }
        _lastPlaylistFingerprint = fp;

        var prevSel = PlaylistGrid.SelectedItem as PlaylistItemDto;
        string? selectedId = prevSel?.Id;
        string? selectedPath = prevSel?.FilePath;
        int prevSelIdx = PlaylistGrid.SelectedIndex;

        _suppressPlaylistSelectionChanged = true;
        try
        {
            _playlist.Clear();
            foreach (var it in items) _playlist.Add(it);

            RecalculateRundownTilesAndStartTimes();
            ApplyRundownFilter();
            CapturePlaylistSnapshot();

            if (selectedId != null)
            {
                PlaylistItemDto? match = null;
                if (prevSelIdx >= 0 && prevSelIdx < _playlist.Count &&
                    _playlist[prevSelIdx].Id == selectedId &&
                    string.Equals(_playlist[prevSelIdx].FilePath, selectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    match = _playlist[prevSelIdx];
                }
                match ??= _playlist.FirstOrDefault(x =>
                    x.Id == selectedId &&
                    string.Equals(x.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase));
                match ??= _playlist.FirstOrDefault(x => x.Id == selectedId);
                if (match != null) PlaylistGrid.SelectedItem = match;
            }
        }
        finally
        {
            _suppressPlaylistSelectionChanged = false;
        }
    }

    // =========================================================================
    // TRANSPORT CONTROLS (CUE, PLAY, HOLD, TAKE NEXT, JUMP, STOP, LIVE, SLATE)
    // =========================================================================

    private async void PlayBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: PLAY");
        var r = await _rpc.CallAsync("transport.play");
        if (!r.Ok) MessageBox.Show(r.Error, "Play Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshPlaylistAsync();
    }

    private async void PauseBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: HOLD / PAUSE");
        await _rpc.CallAsync("transport.pause");
    }

    private async void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: STOP");
        await _rpc.CallAsync("transport.stop");
        await RefreshPlaylistAsync();
    }

    private async void TakeNextBtn_Click(object sender, RoutedEventArgs e)
    {
        _ctrlLog.Info("Operator", "Komut: TAKE NEXT");
        var r = await _rpc.CallAsync("transport.next");
        if (!r.Ok) MessageBox.Show(r.Error, "Take Next Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshPlaylistAsync();
    }

    private async void CueSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistItemDto item)
        {
            MessageBox.Show(
                IsEnglish ? "Select a playlist row to CUE first." : "CUE (kafaya alma) için önce listeden bir satır seçin.",
                "CUE", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ctrlLog.Info("Operator", $"Komut: CUE -> {item.Title}");
        var r = await _rpc.CallAsync("transport.cue", new { item_id = item.Id });
        if (!r.Ok) MessageBox.Show(r.Error, IsEnglish ? "Cue Error" : "CUE Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshPlaylistAsync();
    }

    private async void JumpSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistItemDto item)
        {
            MessageBox.Show("JUMP için önce listeden bir satır seçin.", "JUMP", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ctrlLog.Info("Operator", $"Komut: JUMP -> {item.Title}");
        var r = await _rpc.CallAsync("transport.jump", new { item_id = item.Id });
        if (!r.Ok) MessageBox.Show(r.Error, "JUMP Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshPlaylistAsync();
    }

    private async void LiveOverrideBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_liveOverrideActive;

        string msg = next
            ? (IsEnglish
                ? "Are you sure you want to OVERRIDE the playlist and switch SDI 1 immediately to LIVE SDI INPUT?"
                : "Yayın akışını geçici olarak ezip SDI 1 çıkışını anında CANLI (SDI Giriş) yayınına geçirmek istediğinize emin misiniz?")
            : (IsEnglish
                ? "Are you sure you want to exit LIVE SDI override and return to the playlist?"
                : "CANLI (SDI Giriş) yayınını kapatıp normal yayın akışına (playlist) dönmek istediğinize emin misiniz?");

        string caption = IsEnglish ? "Confirm LIVE Override" : "CANLI Yayın Onayı";
        if (MessageBox.Show(msg, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        _ctrlLog.Info("Operator", next ? "LIVE SDI PASS-THROUGH AÇILDI (Canlı Logo aktif)" : "LIVE SDI KAPATILDI (Önceki logo geri yüklendi)");
        if (next)
        {
            _preLiveOverrideLogoEnabled = _cgLogoOn;
            string curLogo = Path.GetFileName(_lastLogoFileForTheme ?? "");
            if (!string.IsNullOrWhiteSpace(curLogo) && !curLogo.Contains("Canli", StringComparison.OrdinalIgnoreCase))
                _preLiveOverrideLogoFile = curLogo;
            else
                _preLiveOverrideLogoFile = "Semerkand_Tv_Logo_Corner_HD.mov";

            await _rpc.CallAsync("transport.take_live", new { enabled = true });
            await SendLogoUpdateAsync("Semerkand_Tv_Logo_Corner_HD_Canli.mov", true);
        }
        else
        {
            await _rpc.CallAsync("transport.take_live", new { enabled = false });
            string restoreLogo = string.IsNullOrWhiteSpace(_preLiveOverrideLogoFile)
                ? "Semerkand_Tv_Logo_Corner_HD.mov"
                : _preLiveOverrideLogoFile;
            await SendLogoUpdateAsync(restoreLogo, _preLiveOverrideLogoEnabled);
        }
    }

    private async void EmergencySlateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_emergencySlateActive;

        string msg = next
            ? (IsEnglish
                ? "Are you sure you want to cut the current program and put EMERGENCY SLATE (failsafe screen) ON-AIR?"
                : "Mevcut yayını anında kesip ekrana ACİL DURUM (Emergency Slate / Failsafe) görüntüsü vermek istediğinize emin misiniz?")
            : (IsEnglish
                ? "Are you sure you want to turn OFF Emergency Slate and return to normal broadcast?"
                : "ACİL DURUM (Emergency Slate) ekranını kapatıp normal yayına dönmek istediğinize emin misiniz?");

        string caption = IsEnglish ? "Confirm EMERGENCY SLATE" : "ACİL DURUM (SLATE) Onayı";
        if (MessageBox.Show(msg, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        _ctrlLog.Warn("Operator", next ? "ACİL SLATE DEVREYE ALINDI" : "ACİL SLATE KAPATILDI");
        await _rpc.CallAsync("transport.emergency_slate", new { enabled = next });
    }

    private void HeadphoneBtn_Click(object sender, RoutedEventArgs e)
    {
        _headphoneActive = !_headphoneActive;
        if (_headphoneActive)
        {
            _audioMonitor.Start(ActiveEngineHost, ActiveEnginePort, "program");
            HeadphoneBtn.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            HeadphoneBtn.Foreground = Brushes.White;
            HeadphoneBtn.Content = "🔊";
        }
        else
        {
            _audioMonitor.Stop();
            HeadphoneBtn.Background = (Brush)Application.Current.Resources["BtnBg"];
            HeadphoneBtn.Foreground = (Brush)Application.Current.Resources["TextPrimary"];
            HeadphoneBtn.Content = "🔇";
        }
    }

    // =========================================================================
    // RUNDOWN ACTIONS, FILE CHECK, IMPORT/EXPORT, PROPERTIES, KEYBOARD SHORTCUTS
    // =========================================================================

    private void PlaylistGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPlaylistSelectionChanged) return;
        if (PlaylistGrid.SelectedItem is PlaylistItemDto it)
        {
            if (IsToolWindowOpen("PROPERTIES")) PopulateSelectedItemProperties();
            if (IsToolWindowOpen("CLIPPLAYER"))
            {
                _ = LoadPlaylistItemIntoPlayerAsync(it, autoPlay: false);
            }
        }
    }

    private async void PlaylistGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is PlaylistItemDto)
        {
            await OpenToolWindowAsync("PROPERTIES");
        }
    }

    private async void OpenPropsForSelected_Click(object sender, RoutedEventArgs e)
    {
        await OpenToolWindowAsync("PROPERTIES");
    }

    private void PopulateSelectedItemProperties()
    {
        _propsLookupCts?.Cancel();
        _lastPropItemId = "";
        _lastPropResolvedPreviewPath = "";
        _lastPropResolvedSourceLabel = "";

        if (PlaylistGrid.SelectedItem is not PlaylistItemDto it)
        {
            PropMamDbIdText.Text = "--";
            PropFileIdText.Text = "--";
            PropNameText.Text = "Listeden bir satır seçin";
            PropFormatMetaText.Text = "";
            PropStorageBadgesText.Text = "--";
            PropSourcePathBox.Text = "";
            PropFilePathBox.Text = "";
            PropDurationTrimText.Text = "--";
            PropStatusText.Text = "Detayları görmek için yayın akışından bir satır seçin.";
            PropStatusText.Foreground = ThemeInfoBrush;
            PropPreviewOpenBtn.IsEnabled = false;
            return;
        }

        PropFileIdText.Text = it.FileIdText;
        PropNameText.Text = it.NameText;
        PropFilePathBox.Text = string.IsNullOrWhiteSpace(it.FilePath) ? "(Canlı SDI Girişi)" : it.FilePath;
        PropPreviewOpenBtn.IsEnabled = it.Type != "LIVE";

        string trimSummary = it.HasTrim
            ? $"  |  Trim: {(string.IsNullOrEmpty(it.TrimInText) ? "00:00:00.00" : it.TrimInText)} → {(string.IsNullOrEmpty(it.TrimOutText) ? "SON" : it.TrimOutText)}"
            : "  |  Trim Yok";
        PropDurationTrimText.Text = $"{it.DurationDotTc}{trimSummary}";

        string fn = Path.GetFileName(it.FilePath);
        var syncRow = FindManifestMetadataForItem(it);

        PropMamDbIdText.Text = syncRow?.MamFileId is > 0 ? $"#{syncRow.MamFileId}" : "Sorgulanıyor...";
        if (syncRow != null)
        {
            var mParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(syncRow.ProgramTitle) && !syncRow.ProgramTitle.Equals(it.NameText, StringComparison.OrdinalIgnoreCase))
                mParts.Add(syncRow.ProgramTitle);
            if (!string.IsNullOrWhiteSpace(syncRow.EpisodeNo)) mParts.Add($"Bölüm {syncRow.EpisodeNo}");
            if (!string.IsNullOrWhiteSpace(syncRow.PartNo)) mParts.Add($"Part {syncRow.PartNo}");
            if (!string.IsNullOrWhiteSpace(syncRow.Category)) mParts.Add(syncRow.Category);
            if (!string.IsNullOrWhiteSpace(syncRow.Resolution) || !string.IsNullOrWhiteSpace(syncRow.Codec))
                mParts.Add($"{syncRow.Resolution} {syncRow.Codec}".Trim());
            if (!string.IsNullOrWhiteSpace(syncRow.SizeFormatted)) mParts.Add(syncRow.SizeFormatted);
            if (!string.IsNullOrWhiteSpace(syncRow.PhysicalFileName) && !syncRow.PhysicalFileName.Equals(fn, StringComparison.OrdinalIgnoreCase))
                mParts.Add($"MAM Dosya: {syncRow.PhysicalFileName}");
            if (!string.IsNullOrWhiteSpace(syncRow.Note)) mParts.Add(syncRow.Note);
            PropFormatMetaText.Text = string.Join("  •  ", mParts);
        }
        else
        {
            PropFormatMetaText.Text = string.IsNullOrWhiteSpace(it.Category) ? "" : $"Kategori: {it.Category}";
        }
        PropStorageBadgesText.Text = it.Type == "LIVE" ? "● Canlı SDI Girişi" : "Kontrol ediliyor...";
        PropSourcePathBox.Text = it.Type == "LIVE" ? "" : (syncRow?.SmbHighResPath ?? "");

        if (it.Type == "LIVE")
        {
            PropStatusText.Text = $"● CANLI SDI YAYINI | Durum: {it.SeeText}";
            PropStatusText.Foreground = ThemeInfoBrush;
            return;
        }

        if (it.FileMissing)
        {
            string extra = syncRow != null ? $"\nTransfer Durumu: {syncRow.Status} ({syncRow.ProgressText})" : "";
            PropStatusText.Text = $"✖ SUNUCUDA (D:\\Clips) BULUNAMADI!\n{it.ErrorMessage}{extra}";
            PropStatusText.Foreground = ThemeErrBrush;
        }
        else if (it.State == "ON_AIR")
        {
            PropStatusText.Text = $"▶ ŞU AN YAYINDA (ON-AIR) • D:\\Clips içinde doğrulandı";
            PropStatusText.Foreground = ThemeOkBrush;
        }
        else if (it.State == "CUED")
        {
            PropStatusText.Text = $"▼ SIRADAKİ KLİP (CUED — Kafaya Alındı) • D:\\Clips içinde hazır";
            PropStatusText.Foreground = ThemeWarnBrush;
        }
        else if (it.State == "DONE")
        {
            PropStatusText.Text = $"✓ YAYINLANDI (BİTTİ) • D:\\Clips içinde mevcut";
            PropStatusText.Foreground = ThemeInfoBrush;
        }
        else if (it.HasWarning)
        {
            PropStatusText.Text = $"⚠ D:\\Clips içinde mevcut (Uyarılı): {it.EffectiveWarningText}";
            PropStatusText.Foreground = ThemeWarnBrush;
        }
        else
        {
            string syncInfo = syncRow != null ? $" • Son İşlem: {syncRow.ProgressText}" : "";
            PropStatusText.Text = $"✓ SİSTEM ALDI — D:\\Clips içinde hazır (1080i50){syncInfo}";
            PropStatusText.Foreground = ThemeOkBrush;
        }

        // Async MAM DB + 172.30.6.70 Archive/TV MAM location enrichment (zero UI blocking)
        _propsLookupCts = new CancellationTokenSource();
        var ct = _propsLookupCts.Token;
        _ = EnrichPropertiesFromMamAndArchiveAsync(it, syncRow, ct);
    }

    private async Task EnrichPropertiesFromMamAndArchiveAsync(PlaylistItemDto it, DailySyncRow? syncRow, CancellationToken ct)
    {
        try
        {
            string fn = Path.GetFileName(it.FilePath);
            // If manifest.json / klipler.csv ALREADY has all details AND valid 172.30.6.70 Yayın Arşivi path, skip redundant SQL query!
            bool hasCompleteManifest = syncRow != null && syncRow.MamFileId is > 0 && !string.IsNullOrWhiteSpace(syncRow.SmbHighResPath);

            var (previewPath, previewLabel) = await ResolvePreviewFromArchiveOrMamAsync(
                fn, it.NameText, syncRow?.MamFileId, syncRow?.SmbHighResPath,
                manifestRow: syncRow, ct: ct);
            if (ct.IsCancellationRequested) return;

            MamClipDetailsDto? details = null;
            if (!hasCompleteManifest)
            {
                details = await _mam.LookupClipDetailsAsync(string.IsNullOrEmpty(fn) ? it.NameText : fn, syncRow?.MamFileId, ct);
                if (ct.IsCancellationRequested) return;
            }

            // Only update UI if the same row is still selected
            if ((PlaylistGrid.SelectedItem as PlaylistItemDto)?.Id != it.Id) return;

            _lastPropItemId = it.Id;
            _lastPropResolvedPreviewPath = previewPath;
            _lastPropResolvedSourceLabel = previewLabel;

            if (syncRow?.MamFileId is > 0)
            {
                PropMamDbIdText.Text = $"#{syncRow.MamFileId} (Manifest/CSV)";
            }
            else if (details != null)
            {
                PropMamDbIdText.Text = $"#{details.FileId}";
                var metaParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(details.CategoryName)) metaParts.Add($"Kategori: {details.CategoryName}");
                if (details.FormatSummary != "--") metaParts.Add(details.FormatSummary);
                if (details.SizeText != "--") metaParts.Add(details.SizeText);
                if (details.CreatedAt > DateTime.MinValue) metaParts.Add($"Kayıt: {details.CreatedAt:dd.MM.yyyy}");
                PropFormatMetaText.Text = string.Join("  •  ", metaParts);
            }
            else
            {
                PropMamDbIdText.Text = "MAM kaydı yok";
            }

            var badges = new List<string>();
            if (!it.FileMissing) badges.Add("📺 Yayın Sunucusu (D:\\Clips)");
            if (syncRow != null)
            {
                if (syncRow.ExistsOnSmb && !string.IsNullOrWhiteSpace(syncRow.SmbHighResPath))
                    badges.Add("📂 Yayın Arşivi (172.30.6.70)");
                if (!string.IsNullOrWhiteSpace(syncRow.MamServerPath))
                    badges.Add("🗄 TV MAM (172.30.6.70)");
                if (syncRow.HasProxy)
                    badges.Add("🎞 LowRes Proxy");
            }
            if (details != null)
            {
                foreach (var loc in details.Locations)
                {
                    if (!badges.Contains(loc.LocationLabel))
                        badges.Add(loc.LocationLabel);
                }
            }
            if (!string.IsNullOrEmpty(previewPath) && File.Exists(previewPath) && !badges.Contains(previewLabel))
                badges.Add(previewLabel);

            PropStorageBadgesText.Text = badges.Count > 0 ? string.Join("   |   ", badges) : "✖ Arşiv & MAM konumu bulunamadı";
            PropSourcePathBox.Text = string.IsNullOrEmpty(previewPath)
                ? "172.30.6.70 Yayın Arşivi / TV MAM'da dosya yolu bulunamadı"
                : previewPath;
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async void AssignRowLogoMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi) return;
        var selected = PlaylistGrid.SelectedItems.OfType<PlaylistItemDto>().ToList();
        if (selected.Count == 0) return;
        string logo = mi.Tag?.ToString() ?? "";
        foreach (var it in selected)
        {
            await _rpc.CallAsync("playlist.update_item", new { item_id = it.Id, logo_file = logo });
        }
        await RefreshPlaylistAsync();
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
        var selected = PlaylistGrid.SelectedItems.OfType<PlaylistItemDto>().ToList();
        if (selected.Count == 0) return;
        if (selected.Count > 1)
        {
            if (MessageBox.Show($"Seçili {selected.Count} satır yayın listesinden silinsin mi? (Yayındaki klip korunur)",
                    "Çoklu Satır Sil", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }
        var snapshot = _playlist.ToList();
        foreach (var item in selected)
        {
            await RestoreAutoReturnLogoForRemovedLiveAsync(item, snapshot);
            await _rpc.CallAsync("playlist.remove", new { item_id = item.Id });
        }
        await RefreshPlaylistAsync();
    }

    private async void ClearPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Yayın listesi tamamen temizlensin mi? (Şu an yayındaki klip varsa korunur)", "Listeyi Temizle",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await _rpc.CallAsync("playlist.clear");
        await RefreshPlaylistAsync();
        OnEnginePlaylistCleared();
        _ctrlLog.Info("Operator", "Yayın listesi temizlendi.");
    }

    private async void ClearDoneItemsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var doneItems = _playlist.Where(x => x.State == "DONE").ToList();
        if (doneItems.Count == 0)
        {
            BottomStatusLeft.Text = "Temizlenecek geçmiş (BİTTİ) satır bulunmuyor.";
            return;
        }
        if (MessageBox.Show(
                $"Geçmişte oynayıp tamamlanan {doneItems.Count} adet BİTTİ satırı listeden temizlensin mi?\n\n(Yayındaki, kafadaki ve gelecek satırlara dokunulmaz; rapor ve log kayıtları silinmez.)",
                "Bitenleri Temizle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        int removed = 0;
        foreach (var it in doneItems)
        {
            var r = await _rpc.CallAsync("playlist.remove", new { item_id = it.Id });
            if (r.Ok) removed++;
        }
        await RefreshPlaylistAsync();
        BottomStatusLeft.Text = $"🧹 {removed} adet geçmiş (BİTTİ) satır temizlendi.";
        _ctrlLog.Info("Operator", $"Geçmiş BİTTİ satırları manuel temizlendi ({removed} satır).");
    }

    private async void VerifyFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var r = await _rpc.CallAsync("playlist.verify_files");
        await RefreshPlaylistAsync();
        if (r.Ok && r.Result.TryGetProperty("missing_count", out var mcEl))
        {
            int missing = mcEl.GetInt32();
            _ctrlLog.Info("Operator", $"Dosya doğrulama tamamlandı: {missing} eksik dosya.");
            if (missing > 0)
                MessageBox.Show($"Listede {missing} adet diskte bulunamayan (MISSING) dosya tespit edildi!",
                    "Dosya Kontrol Sonucu", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void LoadPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_bulkPlaylistLoading) return;
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Liste yüklemek için önce Engine bağlantısı kurulmalıdır.", "Bağlı Değil", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new OpenFileDialog
        {
            Title = "Manuel Yayın Akışı (Playlist) Yükle (.lpl / .json / .csv)",
            Filter = "Libero & Yayın Listeleri (*.lpl;*.json;*.csv;*.xml;*.xpl;*.m3u;*.txt)|*.lpl;*.json;*.csv;*.xml;*.xpl;*.m3u;*.txt|Libero LPL (*.lpl)|*.lpl|Tüm Dosyalar (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        await LoadPlaylistFromFilePathAsync(dlg.FileName);
    }

    private void PlaylistGrid_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            bool valid = files != null && files.Any(f =>
                Path.GetExtension(f).ToLowerInvariant() is ".lpl" or ".json" or ".csv" or ".xml" or ".xpl" or ".m3u" or ".txt");
            e.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }
    }

    private async void PlaylistGrid_Drop(object sender, DragEventArgs e)
    {
        if (_bulkPlaylistLoading) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        string? file = files?.FirstOrDefault(f =>
            Path.GetExtension(f).ToLowerInvariant() is ".lpl" or ".json" or ".csv" or ".xml" or ".xpl" or ".m3u" or ".txt");
        if (!string.IsNullOrEmpty(file))
        {
            e.Handled = true;
            await LoadPlaylistFromFilePathAsync(file);
        }
    }

    /// <summary>
    /// Sends large playlists to BroadcastEngineService in safe 25-item atomic batches so spinning-disk MXF probing
    /// NEVER triggers a 30s RPC timeout, while keeping strict 1..N order and live progress updates.
    /// Automatically falls back to sequential add_clip on older Engine versions (&lt; v1.5.8).
    /// </summary>
    private async Task<(bool Ok, int Added, string FirstItemId, string Error)> AddPlaylistItemsChunkedAsync(
        List<object> batchItems,
        Action<int, int>? onProgress = null,
        Func<int, Task<RpcResponse>>? legacyFallbackCall = null)
    {
        if (batchItems.Count == 0) return (true, 0, "", "");

        const int chunkSize = 25;
        int total = batchItems.Count;
        int added = 0;
        string firstItemId = "";
        bool useLegacy = false;

        for (int offset = 0; offset < total; offset += chunkSize)
        {
            int count = Math.Min(chunkSize, total - offset);
            if (!useLegacy)
            {
                var slice = batchItems.GetRange(offset, count);
                var resp = await _rpc.CallAsync("playlist.add_batch", new { items = slice }, timeoutMs: 45000);
                if (resp.Ok)
                {
                    added += resp.Result.TryGetProperty("added", out var aEl) ? aEl.GetInt32() : count;
                    if (string.IsNullOrEmpty(firstItemId) && resp.Result.TryGetProperty("first_item_id", out var fidEl))
                        firstItemId = fidEl.GetString() ?? "";
                    onProgress?.Invoke(Math.Min(offset + count, total), total);
                    continue;
                }
                if (resp.Error.Contains("Unknown method", StringComparison.OrdinalIgnoreCase))
                {
                    useLegacy = true;
                }
                else
                {
                    return (false, added, firstItemId, resp.Error);
                }
            }

            // Legacy sequential fallback (< v1.5.8)
            for (int i = offset; i < offset + count; i++)
            {
                var r = legacyFallbackCall != null
                    ? await legacyFallbackCall(i)
                    : await _rpc.CallAsync("playlist.add_clip", batchItems[i], timeoutMs: 15000);
                if (r.Ok)
                {
                    added++;
                    if (string.IsNullOrEmpty(firstItemId) && r.Result.TryGetProperty("item_id", out var idEl))
                        firstItemId = idEl.GetString() ?? "";
                }
                else if (!_rpc.IsConnected)
                {
                    return (false, added, firstItemId, r.Error);
                }
                if ((i + 1) % 10 == 0 || i + 1 == total)
                    onProgress?.Invoke(i + 1, total);
            }
        }

        return (true, added, firstItemId, "");
    }

    private async Task LoadPlaylistFromFilePathAsync(string filePath)
    {
        if (_bulkPlaylistLoading) return;
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Liste yüklemek için önce Yayın Motoru (206) bağlantısı olmalıdır.", "Bağlı Değil", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _bulkPlaylistLoading = true;
        if (BtnQuickManualPlaylist != null)
        {
            BtnQuickManualPlaylist.IsEnabled = false;
            BtnQuickManualPlaylist.Content = "⏳ Yükleniyor...";
        }

        try
        {
            var knownLogos = _logoFiles.Select(l => l.FileName).ToList();
            var entries = await Task.Run(() => PlaylistFileService.LoadFromFile(filePath, _serverClipsDir, knownLogos));
            if (entries.Count == 0)
            {
                MessageBox.Show("Dosyada geçerli yayın öğesi bulunamadı.", "Boş Liste", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string fileName = Path.GetFileName(filePath);
            bool clearFirst = false;
            bool hadExistingItems = _playlist.Count > 0;

            if (hadExistingItems)
            {
                var choice = MessageBox.Show(
                    $"'{fileName}' dosyasında {entries.Count} satır bulundu.\n\n" +
                    $"• EVET  → Mevcut listenin ALTINA ekle (önerilen)\n" +
                    $"• HAYIR → Mevcut listeyi TEMİZLE ve bu listeyi sıfırdan yükle\n" +
                    $"• İPTAL → Vazgeç",
                    "Manuel Liste Yükleme",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question,
                    MessageBoxResult.Yes);
                if (choice == MessageBoxResult.Cancel) return;
                clearFirst = (choice == MessageBoxResult.No);
            }
            else
            {
                var okLoad = MessageBox.Show(
                    $"'{fileName}' dosyası ({entries.Count} satır) yayın motoruna yüklensin mi?",
                    "Manuel Liste Yükleme",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.Yes);
                if (okLoad != MessageBoxResult.Yes) return;
            }

            if (clearFirst)
            {
                await _rpc.CallAsync("playlist.clear", timeoutMs: 8000);
                hadExistingItems = false;
            }

            string lastEffectiveLogo = "";
            var batchItems = new List<object>(entries.Count);

            foreach (var ent in entries)
            {
                string emitLogo;
                if (ent.HasExplicitLogoSchedule)
                {
                    // Libero .lpl files already mark exact logo transition points — preserve them cleanly!
                    emitLogo = ent.LogoFile;
                }
                else
                {
                    string desiredLogo = !string.IsNullOrEmpty(ent.LogoFile)
                        ? ent.LogoFile
                        : LiberoMamService.SuggestLogoForItem(ent.Title, ent.Category, _settings.AutoAssignLogoByCategory);
                    if (!string.IsNullOrWhiteSpace(desiredLogo) &&
                        !string.Equals(desiredLogo, lastEffectiveLogo, StringComparison.OrdinalIgnoreCase))
                    {
                        emitLogo = desiredLogo;
                        lastEffectiveLogo = desiredLogo;
                    }
                    else
                    {
                        emitLogo = "";
                    }
                }

                batchItems.Add(new
                {
                    is_live = ent.IsLive,
                    path = ent.FilePath,
                    title = ent.Title,
                    in_frame = ent.InFrame,
                    out_frame = ent.OutFrame,
                    logo_file = emitLogo,
                    category = ent.Category,
                    loop = ent.Loop,
                    allow_missing = true,
                    expected_duration_frames = ent.DurationFrames
                });
            }

            BottomStatusLeft.Text = $"⏳ Manuel liste yükleniyor: {fileName} (0/{batchItems.Count})...";
            ShowPlaylistLoading("Yayın Listesi Yükleniyor...", fileName, 0, batchItems.Count);
            var (batchOk, added, firstAddedItemId, batchErr) = await AddPlaylistItemsChunkedAsync(
                batchItems,
                onProgress: (done, total) =>
                {
                    BottomStatusLeft.Text = $"⏳ Manuel liste yükleniyor: {done}/{total} ({fileName})...";
                    UpdatePlaylistLoadingProgress(done, total, fileName);
                    if (BtnQuickManualPlaylist != null)
                        BtnQuickManualPlaylist.Content = $"⏳ {done}/{total}";
                },
                legacyFallbackCall: i =>
                {
                    var ent = entries[i];
                    return ent.IsLive
                        ? _rpc.CallAsync("playlist.add_live", new { title = ent.Title, duration_frames = ent.DurationFrames, logo_file = ent.LogoFile }, timeoutMs: 15000)
                        : _rpc.CallAsync("playlist.add_clip", batchItems[i], timeoutMs: 15000);
                });

            if (!batchOk)
            {
                MessageBox.Show($"Liste ekleme hatası ({added}/{batchItems.Count} eklendi): {batchErr}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
                await RefreshPlaylistAsync(forceRebuild: true);
                return;
            }

            if (hadExistingItems && !string.IsNullOrEmpty(firstAddedItemId) && _orch != null && _orch.IsConfigured)
            {
                try
                {
                    await _orch.RegisterRolloverBoundaryAsync(
                        _settings.PlaylistChannelCode,
                        DateTime.Today.ToString("yyyy-MM-dd"),
                        fileName,
                        firstAddedItemId,
                        added);
                }
                catch { /* Offline-safe: Orchestrator unreachable should not block manual load */ }
            }

            await _rpc.CallAsync("playlist.verify_files", timeoutMs: 45000);
            await RefreshPlaylistAsync(forceRebuild: true);
            BottomStatusLeft.Text = $"✓ Manuel liste yüklendi: {fileName} ({added}/{entries.Count} satır)";
            _ctrlLog.Info("Operator", $"Manuel liste yüklendi: {fileName} ({added}/{entries.Count} satır, temizle={clearFirst})");
        }
        catch (Exception ex)
        {
            MessageBox.Show("Liste okuma hatası: " + ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _bulkPlaylistLoading = false;
            HidePlaylistLoading();
            if (BtnQuickManualPlaylist != null)
            {
                BtnQuickManualPlaylist.IsEnabled = true;
                BtnQuickManualPlaylist.Content = "📂  Liste Yükle (.lpl)";
            }
        }
    }

    private void SavePlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Yayın Akışını Kaydet",
            Filter = "Broadcast Rundown JSON (*.json)|*.json",
            FileName = $"Rundown_{_settings.ChannelName}_{DateTime.Now:yyyyMMdd_HHmm}.json"
        };
        if (dlg.ShowDialog() != true) return;
        PlaylistFileService.SaveToJson(dlg.FileName, _playlist);
        _ctrlLog.Info("Operator", $"Liste kaydedildi: {dlg.FileName}");
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is PasswordBox) return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (ctrl && e.Key == Key.C && PlaylistGrid.SelectedItems.Count > 0)
        {
            CopySelectedBtn_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.X && PlaylistGrid.SelectedItems.Count > 0)
        {
            CutSelectedBtn_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.V && _clipboardItems.Count > 0)
        {
            PasteBelowBtn_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.G)
        {
            GoToOnAirBtn_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.M && PlaylistGrid.SelectedItems.Count > 0)
        {
            ToggleMarkSelected_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5)
        {
            VerifyFilesBtn_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && PlaylistGrid.SelectedItem != null)
        {
            RemoveItemBtn_Click(sender, e);
            e.Handled = true;
        }
    }

    // =========================================================================
    // LIBERO MAM (192.168.3.254 / LIBEROMAMSK) & LOCAL DISK SEARCH PANEL
    // =========================================================================

    private async Task InitMamBackgroundAsync()
    {
        var (ok, msg, count) = await _mam.TestConnectionAsync();
        TopMamBadge.Text = ok ? $"MAM: BAĞLI ({count:N0} klip)" : "MAM: BAĞLANTI YOK";
        TopMamBadge.Foreground = ok ? ThemeInfoBrush : ThemeWarnBrush;
        SetMamStatusText.Text = msg;

        if (ok)
        {
            var cats = await _mam.GetCategoriesAsync();
            _mamCategories.Clear();
            foreach (var c in cats) _mamCategories.Add(c);
            if (_mamCategories.Count > 0) SearchCategoryCombo.SelectedIndex = 0;
            _mamLoadedOnce = true;
        }
    }

    private void UpdateSearchSourceButtonColors()
    {
        bool isMam = _searchSource == "MAM";
        bool isArch = _searchSource == "ARCHIVE";
        bool isLocal = _searchSource == "LOCAL";
        var res = Application.Current.Resources;
        var activeBg = new SolidColorBrush(Color.FromRgb(21, 101, 192));
        var idleBg = (Brush)res["BtnBg"];
        var idleFg = (Brush)res["TextPrimary"];

        SearchSourceMamBtn.Background = isMam ? activeBg : idleBg;
        SearchSourceMamBtn.Foreground = isMam ? Brushes.White : idleFg;
        SearchSourceArchiveBtn.Background = isArch ? activeBg : idleBg;
        SearchSourceArchiveBtn.Foreground = isArch ? Brushes.White : idleFg;
        SearchSourceLocalBtn.Background = isLocal ? activeBg : idleBg;
        SearchSourceLocalBtn.Foreground = isLocal ? Brushes.White : idleFg;
    }

    private async void SearchSourceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string src) return;
        _searchSource = src;
        bool isMam = src == "MAM";
        bool isArch = src == "ARCHIVE";
        bool isLocal = src == "LOCAL";
        UpdateSearchSourceButtonColors();

        MamFilterRow.Visibility = isMam ? Visibility.Visible : Visibility.Collapsed;
        SearchRefreshArchiveBtn.Visibility = isArch ? Visibility.Visible : Visibility.Collapsed;
        MamSearchGrid.Visibility = isMam ? Visibility.Visible : Visibility.Collapsed;
        ArchiveSearchGrid.Visibility = isArch ? Visibility.Visible : Visibility.Collapsed;
        LocalClipsGrid.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;

        await ExecuteSearchAsync();
    }

    private async void SearchExecuteBtn_Click(object sender, RoutedEventArgs e) => await ExecuteSearchAsync();

    private async void SearchQueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _searchDebounceTimer?.Stop();
            await ExecuteSearchAsync();
        }
    }

    private async void SearchFilterChanged(object sender, RoutedEventArgs e)
    {
        if (IsToolWindowOpen("SEARCH") && _searchSource == "MAM")
            await ExecuteSearchAsync();
    }

    private async Task ExecuteSearchAsync()
    {
        string q = SearchQueryBox.Text.Trim();
        if (_searchSource == "MAM")
        {
            _searchCts?.Cancel();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;

            if (string.IsNullOrWhiteSpace(q))
            {
                _mamResults.Clear();
                SearchStatusText.Text = "Aramak için klip adı, dosya adı veya ID yazın...";
                return;
            }

            SearchStatusText.Text = $"MAM aranıyor: \"{q}\"...";
            try
            {
                int catId = (SearchCategoryCombo.SelectedItem as MamCategoryDto)?.CategoryId ?? 0;
                bool onlyServer = SearchOnlyOnServerCheck.IsChecked == true;
                var list = await _mam.SearchMediaAsync(q, catId, onlyServer, requireQuery: true, ct: ct);
                if (ct.IsCancellationRequested) return;
                _mamResults.Clear();
                foreach (var it in list) _mamResults.Add(it);
                SearchStatusText.Text = $"Libero MAM: {list.Count:N0} sonuç bulundu";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                SearchStatusText.Text = "MAM Hatası: " + ex.Message;
            }
        }
        else if (_searchSource == "ARCHIVE")
        {
            await RunArchiveSearchAsync(forceReindex: false);
        }
        else
        {
            if (_allLocalClips.Count == 0 && _rpc.IsConnected)
                await RefreshLocalClipsAsync(false);
            ApplyLocalClipFilter();
            SearchStatusText.Text = $"Sunucu Disk ({_serverClipsDir}): {_filteredLocalClips.Count:N0} klip";
        }
    }

    private async Task RefreshLocalClipsAsync(bool rescan)
    {
        var resp = await _rpc.CallAsync("clips.list", new { mxf_only = true, rescan });
        if (!resp.Ok || !resp.Result.TryGetProperty("clips", out var clipsEl)) return;
        _allLocalClips = JsonSerializer.Deserialize<List<ClipMetadataDto>>(clipsEl.GetRawText()) ?? new();
        ApplyLocalClipFilter();
    }

    private void ApplyLocalClipFilter()
    {
        string q = SearchQueryBox.Text.Trim();
        _filteredLocalClips.Clear();
        foreach (var c in _allLocalClips)
        {
            if (string.IsNullOrEmpty(q) || c.FileName.Contains(q, StringComparison.OrdinalIgnoreCase))
                _filteredLocalClips.Add(c);
        }
    }

    private async void MamSearchGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await AddSelectedSearchItemsAsync(insertAfterSelected: true);
    private async void LocalClipsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await AddSelectedSearchItemsAsync(insertAfterSelected: true);
    private async void SearchAddEndBtn_Click(object sender, RoutedEventArgs e) => await AddSelectedSearchItemsAsync(insertAfterSelected: false);
    private async void SearchInsertAfterBtn_Click(object sender, RoutedEventArgs e) => await AddSelectedSearchItemsAsync(insertAfterSelected: true);

    private async Task AddSelectedSearchItemsAsync(bool insertAfterSelected)
    {
        if (!_rpc.IsConnected) return;
        int insertIdx = insertAfterSelected && PlaylistGrid.SelectedIndex >= 0 ? PlaylistGrid.SelectedIndex + 1 : -1;

        if (_searchSource == "MAM")
        {
            var selected = MamSearchGrid.SelectedItems.OfType<MamMediaItemDto>().ToList();
            foreach (var m in selected)
            {
                string path = Path.Combine(_serverClipsDir, m.FileName);
                string logo = LiberoMamService.SuggestLogoForItem(m.Name, m.CategoryName, _settings.AutoAssignLogoByCategory);
                RememberManualClipHint(m.FileName, m.FileId, m.HighResPath, 0);
                await _rpc.CallAsync("playlist.add_clip", new
                {
                    path,
                    title = m.Name,
                    logo_file = logo,
                    category = m.CategoryName,
                    allow_missing = true,
                    expected_duration_frames = m.DurationFrames,
                    insert_index = insertIdx
                });
                if (insertIdx >= 0) insertIdx++;
            }
        }
        else if (_searchSource == "ARCHIVE")
        {
            var selected = ArchiveSearchGrid.SelectedItems.OfType<ArchiveMediaItemDto>().ToList();
            foreach (var a in selected)
            {
                string path = Path.Combine(_serverClipsDir, a.FileName);
                string title = Path.GetFileNameWithoutExtension(a.FileName);
                string logo = LiberoMamService.SuggestLogoForItem(title, a.RelativeFolder, _settings.AutoAssignLogoByCategory);
                RememberManualClipHint(a.FileName, null, a.FullPath, a.FileSizeBytes);
                await _rpc.CallAsync("playlist.add_clip", new
                {
                    path,
                    title,
                    logo_file = logo,
                    category = a.RelativeFolder,
                    allow_missing = true,
                    insert_index = insertIdx
                });
                if (insertIdx >= 0) insertIdx++;
            }
        }
        else
        {
            var selected = LocalClipsGrid.SelectedItems.OfType<ClipMetadataDto>().ToList();
            foreach (var c in selected)
            {
                string logo = LiberoMamService.SuggestLogoForItem(c.FileName, "", _settings.AutoAssignLogoByCategory);
                await _rpc.CallAsync("playlist.add_clip", new
                {
                    path = c.FilePath,
                    title = Path.GetFileNameWithoutExtension(c.FileName),
                    logo_file = logo,
                    allow_missing = false,
                    insert_index = insertIdx
                });
                if (insertIdx >= 0) insertIdx++;
            }
        }
        await RefreshPlaylistAsync();
    }

    // =========================================================================
    // SETTINGS PANEL (CONNECTION, SDI 1 HARDWARE, MAM DB, LOGS)
    // =========================================================================

    private async void SettingsConnectBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ChannelName = string.IsNullOrWhiteSpace(SetChannelNameBox.Text) ? "Semerkand-TV" : SetChannelNameBox.Text.Trim();
        _settings.EngineHost = SetEngineHostBox.Text.Trim();
        if (int.TryParse(SetEnginePortBox.Text.Trim(), out int p)) _settings.EnginePort = p;
        _settings.Save();
        ApplySettingsToUi();
        await TryConnectAsync();
    }

    private async void TestMamBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.MamServer = SetMamServerBox.Text.Trim();
        _settings.MamDatabase = SetMamDbBox.Text.Trim();
        _settings.MamUser = SetMamUserBox.Text.Trim();
        _settings.MamPassword = SetMamPassBox.Text;
        _settings.AutoAssignLogoByCategory = SetAutoLogoCheck.IsChecked == true;
        _settings.Save();
        _mam.UpdateSettings(_settings);

        SetMamStatusText.Text = "Test ediliyor...";
        await InitMamBackgroundAsync();
    }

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

    private async Task RefreshHardwareConfigAsync()
    {
        var cfgResp = await _rpc.CallAsync("hardware.get_config");
        if (!cfgResp.Ok) return;
        var cfg = JsonSerializer.Deserialize<HardwareConfigDto>(cfgResp.Result.GetRawText());
        if (cfg == null) return;

        SelectComboByTag(HwSdiOut1Combo, cfg.SdiOutputChannel.ToString());
        SelectComboByTag(HwSdiOut2Combo, cfg.SdiOutputMirrorChannel.ToString());
        SelectComboByTag(HwRefCombo, cfg.ReferenceSource);
        HwClipsDirBox.Text = cfg.ClipsDirectory;
        _serverClipsDir = cfg.ClipsDirectory;
        _settings.SdiOutputChannel = cfg.SdiOutputChannel;
    }

    private async void ApplyHardwareBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        int out1 = GetComboTagInt(HwSdiOut1Combo, 1);
        int out2 = GetComboTagInt(HwSdiOut2Combo, 0);
        string refSrc = (HwRefCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "external";

        HwApplyStatusText.Text = "Uygulanıyor...";
        var resp = await _rpc.CallAsync("hardware.apply_config", new
        {
            sdi_output_channel = out1,
            sdi_output_mirror_channel = out2,
            reference_source = refSrc,
            clips_directory = HwClipsDirBox.Text.Trim()
        });

        if (resp.Ok)
        {
            _settings.SdiOutputChannel = out1;
            _settings.Save();
            HwApplyStatusText.Text = $"✓ Uygulandı: SDI {out1} (Mirror: {(out2 == 0 ? "Kapalı" : "SDI " + out2)})";
            HwApplyStatusText.Foreground = ThemeOkBrush;
            await RefreshHardwareConfigAsync();
        }
        else
        {
            HwApplyStatusText.Text = "Hata: " + resp.Error;
            HwApplyStatusText.Foreground = ThemeErrBrush;
        }
    }

    private async void RefreshEngineConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshEngineConfigAsync();
    }

    private async Task RefreshEngineConfigAsync()
    {
        if (!_rpc.IsConnected)
        {
            if (EngConfigStatusText != null)
                EngConfigStatusText.Text = "⚠ Engine bağlı değil — bağlantı kurulunca ayarlar okunur.";
            return;
        }

        EngConnectedEndpointText.Text = $"Aktif Bağlantı: {ActiveEngineHost}:{ActiveEnginePort} (SDI {_settings.SdiOutputChannel})";
        var resp = await _rpc.CallAsync("system.get_engine_config", timeoutMs: 8000);
        if (!resp.Ok)
        {
            EngConfigStatusText.Text = resp.Error.Contains("Unknown method", StringComparison.OrdinalIgnoreCase)
                ? "ℹ Bu tam ayar okuma özelliği için 206 üzerindeki BroadcastEngineService v1.6.2 sürümüne güncellenmelidir."
                : $"⚠ Engine ayarları okunamadı: {resp.Error}";
            EngConfigStatusText.Foreground = ThemeWarnBrush;
            return;
        }

        static string GetStr(JsonElement el, string prop, string def = "") =>
            el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? def) : def;
        static int GetInt(JsonElement el, string prop, int def = 0) =>
            el.TryGetProperty(prop, out var p) && p.TryGetInt32(out int v) ? v : def;
        static bool GetBool(JsonElement el, string prop, bool def = false) =>
            el.TryGetProperty(prop, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : def;

        var r = resp.Result;
        EngConfigPathText.Text = $"Config: {GetStr(r, "config_path", "(bilinmiyor)")}";
        EngNodeIdBox.Text = GetStr(r, "node_id");
        EngRoleCombo.Text = GetStr(r, "role", "master");
        EngBindIpBox.Text = GetStr(r, "ipc_bind_address", "0.0.0.0");
        EngPortBox.Text = GetInt(r, "ipc_port", _settings.EnginePort).ToString();

        EngFailsafeClipBox.Text = GetStr(r, "failsafe_clip_path");
        string fsMode = GetStr(r, "failsafe_mode", "black");
        foreach (ComboBoxItem ci in EngFailsafeModeCombo.Items)
        {
            if (string.Equals(ci.Tag?.ToString(), fsMode, StringComparison.OrdinalIgnoreCase))
            {
                EngFailsafeModeCombo.SelectedItem = ci;
                break;
            }
        }
        EngAutoResumeCheck.IsChecked = GetBool(r, "auto_resume_state", true);
        EngAutoSkipCheck.IsChecked = GetBool(r, "auto_skip_on_fault", true);
        EngBlackAlarmBox.Text = GetInt(r, "black_alarm_sec", 10).ToString();
        EngBlackSkipBox.Text = GetInt(r, "black_autoskip_sec", 32).ToString();
        EngSilenceAlarmBox.Text = GetInt(r, "silence_alarm_sec", 10).ToString();
        EngFreezeAlarmBox.Text = GetInt(r, "freeze_alarm_sec", 10).ToString();
        EngFreezeSkipBox.Text = GetInt(r, "freeze_autoskip_sec", 32).ToString();
        EngStallSkipBox.Text = GetInt(r, "decode_stall_autoskip_ms", 3000).ToString();

        EngClipsDirBox.Text = GetStr(r, "clips_directory");
        EngRecDirBox.Text = GetStr(r, "recordings_directory");
        EngStateFileBox.Text = GetStr(r, "state_file");
        EngLogDirBox.Text = GetStr(r, "log_directory");
        EngGraphicsDirsText.Text = $"Logo: {GetStr(r, "logo_directory", "--")}  |  Bant: {GetStr(r, "banner_directory", "--")}";

        EngBackendBox.Text = GetStr(r, "backend", "aja");
        EngDevIdxBox.Text = GetInt(r, "device_index", 0).ToString();
        EngRefCombo.Text = GetStr(r, "reference_source", "external");
        EngSdiOutBox.Text = GetInt(r, "sdi_output_channel", 1).ToString();
        EngSdiMirrorBox.Text = GetInt(r, "sdi_output_mirror_channel", 0).ToString();
        EngSdiInBox.Text = GetInt(r, "sdi_input_channel", 3).ToString();
        EngSharedCardCheck.IsChecked = GetBool(r, "shared_card_mode", true);
        EngClockMasterCheck.IsChecked = GetBool(r, "card_clock_master", !IsWayChannel);
        EngLiveShmBox.Text = GetStr(r, "shared_live_input_shm");

        EngConfigStatusText.Text = $"✓ Engine ayarları okundu ({DateTime.Now:HH:mm:ss})";
        EngConfigStatusText.Foreground = ThemeOkBrush;
    }

    private async void SaveEngineConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Engine ayarlarını kaydetmek için önce 206 motoruna bağlı olunmalıdır.", "Bağlı Değil", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        static int ParseInt(string? s, int def) => int.TryParse(s?.Trim(), out int v) ? v : def;
        string fsMode = (EngFailsafeModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "black";

        var payload = new Dictionary<string, object>
        {
            ["node_id"] = EngNodeIdBox.Text.Trim(),
            ["role"] = string.IsNullOrWhiteSpace(EngRoleCombo.Text) ? "master" : EngRoleCombo.Text.Trim(),
            ["ipc_bind_address"] = EngBindIpBox.Text.Trim(),
            ["ipc_port"] = ParseInt(EngPortBox.Text, _settings.EnginePort),
            ["failsafe_clip_path"] = EngFailsafeClipBox.Text.Trim(),
            ["failsafe_mode"] = fsMode,
            ["auto_resume_state"] = EngAutoResumeCheck.IsChecked == true,
            ["auto_skip_on_fault"] = EngAutoSkipCheck.IsChecked == true,
            ["black_alarm_sec"] = Math.Clamp(ParseInt(EngBlackAlarmBox.Text, 10), 2, 120),
            ["black_autoskip_sec"] = Math.Clamp(ParseInt(EngBlackSkipBox.Text, 32), 5, 300),
            ["silence_alarm_sec"] = Math.Clamp(ParseInt(EngSilenceAlarmBox.Text, 10), 2, 120),
            ["freeze_alarm_sec"] = Math.Clamp(ParseInt(EngFreezeAlarmBox.Text, 10), 2, 120),
            ["freeze_autoskip_sec"] = Math.Clamp(ParseInt(EngFreezeSkipBox.Text, 32), 5, 300),
            ["decode_stall_autoskip_ms"] = Math.Clamp(ParseInt(EngStallSkipBox.Text, 3000), 1000, 30000),
            ["clips_directory"] = EngClipsDirBox.Text.Trim(),
            ["recordings_directory"] = EngRecDirBox.Text.Trim(),
            ["state_file"] = EngStateFileBox.Text.Trim(),
            ["log_directory"] = EngLogDirBox.Text.Trim(),
            ["backend"] = EngBackendBox.Text.Trim(),
            ["device_index"] = ParseInt(EngDevIdxBox.Text, 0),
            ["reference_source"] = string.IsNullOrWhiteSpace(EngRefCombo.Text) ? "external" : EngRefCombo.Text.Trim(),
            ["sdi_output_channel"] = ParseInt(EngSdiOutBox.Text, 1),
            ["sdi_output_mirror_channel"] = ParseInt(EngSdiMirrorBox.Text, 0),
            ["sdi_input_channel"] = ParseInt(EngSdiInBox.Text, 3),
            ["shared_card_mode"] = EngSharedCardCheck.IsChecked == true,
            ["card_clock_master"] = EngClockMasterCheck.IsChecked == true,
            ["shared_live_input_shm"] = EngLiveShmBox.Text.Trim()
        };

        var resp = await _rpc.CallAsync("system.save_engine_config", payload, timeoutMs: 10000);
        if (!resp.Ok)
        {
            EngConfigStatusText.Text = resp.Error.Contains("Unknown method", StringComparison.OrdinalIgnoreCase)
                ? "⚠ Kaydetmek için 206 üzerindeki BroadcastEngineService v1.6.2 sürümüne güncellenmelidir."
                : $"✖ Kayıt hatası: {resp.Error}";
            EngConfigStatusText.Foreground = ThemeErrBrush;
            return;
        }

        bool restartReq = resp.Result.TryGetProperty("restart_required", out var rr) && rr.GetBoolean();
        EngConfigStatusText.Text = restartReq
            ? "✓ Ayarlar 206'ya kaydedildi. (Port / IP / SDI değişikliğinin devreye girmesi için 206 servisinin yeniden başlatılması gerekir.)"
            : "✓ Ayarlar 206'ya kaydedildi ve canlı olarak uygulandı (yayın kesilmedi).";
        EngConfigStatusText.Foreground = restartReq ? ThemeWarnBrush : ThemeOkBrush;
        _ctrlLog.Info("EngineConfig", $"206 Engine ayarları güncellendi (restart_required={restartReq}).");
    }

    // =========================================================================
    // LOGS
    // =========================================================================

    private async Task RefreshLogsAsync()
    {
        var resp = await _rpc.CallAsync("system.get_logs", new { limit = 250 });
        if (!resp.Ok || !resp.Result.TryGetProperty("entries", out var arrEl)) return;
        _engineLogsCache = JsonSerializer.Deserialize<List<LogEntryDto>>(arrEl.GetRawText()) ?? new();
        int alarmCount = resp.Result.TryGetProperty("alarm_count", out var acEl) ? acEl.GetInt32() : _engineLogsCache.Count(x => x.IsAlarm);
        LogCatAlarmsBtn.Content = $"⚠ Alarm ({alarmCount})";
        RefreshVisibleLogs();
    }

    private void LogCategoryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _selectedLogCategory = tag;
            RefreshVisibleLogs();
        }
    }

    private void LogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (LogSearchPlaceholder != null)
            LogSearchPlaceholder.Visibility = string.IsNullOrEmpty(LogSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RefreshVisibleLogs();
    }

    private void LogsGridResizeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        double cur = double.IsNaN(LogsGrid.Height) ? 420 : LogsGrid.Height;
        LogsGrid.Height = Math.Clamp(cur + e.VerticalChange, 200, 1200);
    }

    private void LogsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogsGrid.SelectedItem is LogEntryDto entry)
        {
            SelectedLogMetaText.Text = $"{entry.Timestamp}  •  {entry.GroupLabel}  •  {entry.Level}  •  {entry.Component}";
            SelectedLogDetailBox.Text = entry.Message;
        }
    }

    private void LogsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopySelectedLogsBtn_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private static string FormatLogEntriesAsText(IEnumerable<LogEntryDto> entries)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in entries)
        {
            sb.AppendLine($"{e.Timestamp}\t{e.GroupLabel}\t{e.Level}\t{e.Component}\t{e.Message}");
        }
        return sb.ToString().TrimEnd();
    }

    private void CopySelectedLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogsGrid.SelectedItems.OfType<LogEntryDto>().ToList();
        var target = selected.Count > 0 ? selected : _visibleLogs.ToList();
        if (target.Count == 0) return;

        try
        {
            Clipboard.SetText(FormatLogEntriesAsText(target));
            LogActionFeedbackText.Text = $"✓ {target.Count} satır panoya kopyalandı";
        }
        catch { }
    }

    private void CopySelectedLogMessageBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogsGrid.SelectedItems.OfType<LogEntryDto>().ToList();
        if (selected.Count == 0) return;

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(x => x.Message)));
            LogActionFeedbackText.Text = $"✓ {selected.Count} mesaj kopyalandı";
        }
        catch { }
    }

    private void CopyAllVisibleLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_visibleLogs.Count == 0) return;
        try
        {
            Clipboard.SetText(FormatLogEntriesAsText(_visibleLogs));
            LogActionFeedbackText.Text = $"✓ Tüm görünür loglar ({_visibleLogs.Count} satır) kopyalandı";
        }
        catch { }
    }

    private void ExportLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogsGrid.SelectedItems.OfType<LogEntryDto>().ToList();
        var toExport = selected.Count > 1 ? selected : _visibleLogs.ToList();
        if (toExport.Count == 0)
        {
            MessageBox.Show("Dışa aktarılacak log kaydı bulunamadı.", "Log Dışa Aktar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Log Kayıtlarını Dışa Aktar",
            FileName = $"Semerkand_Log_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.csv",
            Filter = "CSV Dosyası (Excel Uyumlu) (*.csv)|*.csv|Metin Dosyası (*.txt)|*.txt",
            DefaultExt = ".csv"
        };
        if (dlg.ShowDialog(OwnerWindow) != true) return;

        try
        {
            var utf8Bom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            if (dlg.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(dlg.FileName, FormatLogEntriesAsText(toExport) + Environment.NewLine, utf8Bom);
            }
            else
            {
                static string CsvEsc(string s)
                {
                    if (string.IsNullOrEmpty(s)) return "";
                    if (s.Contains(';') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
                        return "\"" + s.Replace("\"", "\"\"") + "\"";
                    return s;
                }
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("Zaman;Grup;Seviye;Bilesen;Mesaj");
                foreach (var row in toExport)
                {
                    sb.AppendLine($"{CsvEsc(row.Timestamp)};{CsvEsc(row.GroupLabel)};{CsvEsc(row.Level)};{CsvEsc(row.Component)};{CsvEsc(row.Message)}");
                }
                File.WriteAllText(dlg.FileName, sb.ToString(), utf8Bom);
            }
            LogActionFeedbackText.Text = $"✓ {toExport.Count} satır dışa aktarıldı";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Log kaydedilemedi:\n{ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RefreshVisibleLogs()
    {
        var merged = new List<LogEntryDto>(_engineLogsCache.Count + 64);
        merged.AddRange(_engineLogsCache);
        merged.AddRange(_ctrlLog.GetEntries());

        string query = LogSearchBox?.Text?.Trim() ?? "";

        var filtered = merged.Where(e => _selectedLogCategory switch
        {
            "ALARMS" => e.IsAlarm,
            "PLAYOUT" => e.ResolvedCategory == "PLAYOUT",
            "HARDWARE" => e.ResolvedCategory == "HARDWARE",
            _ => true
        }).Where(e =>
            string.IsNullOrEmpty(query) ||
            e.Message.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            e.Component.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            e.Level.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            e.GroupLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
        ).OrderBy(x => x.Timestamp, StringComparer.Ordinal).TakeLast(300).ToList();

        // Preserve user's selected row across background 2s telemetry log refreshes
        string? prevKey = LogsGrid.SelectedItem is LogEntryDto sel ? $"{sel.Timestamp}|{sel.Message}" : null;

        _visibleLogs.Clear();
        foreach (var item in filtered) _visibleLogs.Add(item);

        if (prevKey != null)
        {
            var restored = _visibleLogs.FirstOrDefault(x => $"{x.Timestamp}|{x.Message}" == prevKey);
            if (restored != null) LogsGrid.SelectedItem = restored;
        }
    }

    private void OpenControllerLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = _ctrlLog.CurrentDayDir, UseShellExecute = true }); } catch { }
    }

    // =========================================================================
    // BROADCAST GRAPHICS / CG (LOGO, BANNER, SUBTITLE, CLOCK, IMSAKIYE)
    // =========================================================================

    private string _rundownFilterMode = "ALL";

    private async void OpenDailyListPanelBtn_Click(object sender, RoutedEventArgs e)
    {
        await OpenToolWindowAsync("DAILYSYNC");
    }

    private async void OpenDailyListPanelBorder_Click(object sender, MouseButtonEventArgs e)
    {
        await OpenToolWindowAsync("DAILYSYNC");
    }

    private async void OpenTransfersPanelBtn_Click(object sender, RoutedEventArgs e)
    {
        await OpenToolWindowAsync("TRANSFERS");
    }

    private void RundownFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        _rundownFilterMode = mode;

        var res = Application.Current.Resources;
        var activeBg = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        var activeBorder = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        var idleBg = (Brush)res["BtnBg"];
        var idleBorder = (Brush)res["BtnBorder"];
        var idleFg = (Brush)res["TextPrimary"];

        foreach (var b in new[] { RundownFilterAllBtn, RundownFilterOnAirBtn, RundownFilterPendingBtn, RundownFilterDoneBtn, RundownFilterReklamBtn, RundownFilterProgramBtn, RundownFilterKlipBtn })
        {
            bool match = string.Equals(b.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase);
            b.Background = match ? activeBg : idleBg;
            b.BorderBrush = match ? activeBorder : idleBorder;
            b.Foreground = match ? Brushes.White : idleFg;
        }
        ApplyRundownFilter();
    }

    private void RundownSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (RundownSearchPlaceholder != null)
            RundownSearchPlaceholder.Visibility = string.IsNullOrEmpty(RundownSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyRundownFilter();
    }

    private void ApplyRundownFilter()
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_playlist);
        if (view == null) return;

        // Broadcast rundown must ALWAYS remain in strict 1..N playback order
        if (view.SortDescriptions.Count > 0)
            view.SortDescriptions.Clear();

        string q = RundownSearchBox?.Text?.Trim() ?? "";
        string mode = _rundownFilterMode;

        if (mode == "ALL" && string.IsNullOrEmpty(q))
        {
            view.Filter = null;
            return;
        }

        view.Filter = obj =>
        {
            if (obj is not PlaylistItemDto it) return false;
            bool modeOk = mode switch
            {
                "ON_AIR" => it.State == "ON_AIR",
                "PENDING" => it.State is "READY" or "CUED",
                "DONE" => it.State == "DONE",
                "REKLAM" => it.IsCommercialBreak,
                "PROGRAM" => it.IsProgramItem,
                "MISSING" => it.FileMissing || it.State == "ERROR",
                _ => true
            };
            if (!modeOk) return false;

            if (string.IsNullOrEmpty(q)) return true;
            return it.NameText.Contains(q, StringComparison.OrdinalIgnoreCase)
                || it.FileIdText.Contains(q, StringComparison.OrdinalIgnoreCase)
                || it.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || it.RowNumber.ToString().Equals(q, StringComparison.Ordinal);
        };
    }

    private async void TurnOffAllCgBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        if (_cgLogoOn) await SendLogoUpdateAsync(null, false);
        if (_cgBannerOn) await SendBannerUpdateAsync(false, false);
        if (_cgSubtitleOn) await SendSubtitleUpdateAsync(false);
        if (_cgClockOn) await SendClockUpdateAsync(false);
        if (_cgHtmlOn) await SendHtmlUpdateAsync(false, false);
        _ctrlLog.Info("Operator", "Yayındaki tüm aktif grafikler (Logo/Bant/Altyazı/Saat/İmsakiye) tek tıkla kapatıldı.");
    }

    private GraphicsSummaryDto? _lastGraphicsSummary;

    private void UpdateCgTallyButtons(GraphicsSummaryDto g)
    {
        _lastGraphicsSummary = g;
        _cgLogoOn = g.LogoEnabled;
        _cgBannerOn = g.BannerEnabled;
        _cgSubtitleOn = g.SubtitleEnabled;
        _cgClockOn = g.ClockEnabled;
        _cgHtmlOn = g.HtmlEnabled;

        var onGreen = new SolidColorBrush(Color.FromRgb(46, 125, 50));
        var dotGreen = new SolidColorBrush(Color.FromRgb(0, 230, 118));
        var onPurple = new SolidColorBrush(Color.FromRgb(123, 31, 162));
        var dotPurple = new SolidColorBrush(Color.FromRgb(206, 147, 216));
        var onCyan = new SolidColorBrush(Color.FromRgb(0, 131, 143));
        var dotCyan = new SolidColorBrush(Color.FromRgb(77, 208, 225));
        var dotAmber = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        var dotOff = new SolidColorBrush(Color.FromRgb(55, 71, 79));
        var borderOn = Brushes.White;
        var borderOff = new SolidColorBrush(Color.FromRgb(15, 23, 42));

        DotRailLogo.Background = _cgLogoOn ? dotGreen : dotOff;
        DotRailLogo.BorderBrush = _cgLogoOn ? borderOn : borderOff;
        WinLogoDot.Background = _cgLogoOn ? dotGreen : dotOff;
        CgLogoToggleBtn.Content = _cgLogoOn ? "● LOGO AL (ON-AIR)" : "● LOGO VER";
        CgLogoToggleBtn.Background = _cgLogoOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : onGreen;
        CgLogoStatusText.Text = !string.IsNullOrEmpty(g.LogoError) ? $"Hata: {g.LogoError}"
            : (g.LogoEnabled ? $"YAYINDA: {Path.GetFileName(g.LogoFile)}" : "Kapalı");

        DotRailBanner.Background = _cgBannerOn ? dotPurple : dotOff;
        DotRailBanner.BorderBrush = _cgBannerOn ? borderOn : borderOff;
        WinBannerDot.Background = _cgBannerOn ? dotPurple : dotOff;
        CgBannerToggleBtn.Content = _cgBannerOn ? "● BANT AL (ON-AIR)" : "● BANT VER";
        CgBannerToggleBtn.Background = _cgBannerOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : onPurple;
        CgBannerStatusText.Text = !string.IsNullOrEmpty(g.BannerError) ? $"Hata: {g.BannerError}"
            : (_cgBannerOn ? $"YAYINDA: {Path.GetFileName(g.BannerFile)} ({g.BannerFrameIndex}/{g.BannerTotalFrames})" : "Kapalı");

        DotRailSubtitle.Background = _cgSubtitleOn ? dotCyan : dotOff;
        DotRailSubtitle.BorderBrush = _cgSubtitleOn ? borderOn : borderOff;
        WinSubtitleDot.Background = _cgSubtitleOn ? dotCyan : dotOff;
        CgSubtitleToggleBtn.Content = _cgSubtitleOn ? "● ALTYAZI AL (ON-AIR)" : "● ALTYAZI VER";
        CgSubtitleToggleBtn.Background = _cgSubtitleOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : onCyan;

        DotRailClock.Background = _cgClockOn ? dotGreen : dotOff;
        DotRailClock.BorderBrush = _cgClockOn ? borderOn : borderOff;
        WinClockDot.Background = _cgClockOn ? dotGreen : dotOff;
        CgClockToggleBtn.Content = _cgClockOn ? "● SAAT AL (ON-AIR)" : "● SAAT VER";
        CgClockToggleBtn.Background = _cgClockOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : onGreen;

        DotRailHtml.Background = _cgHtmlOn ? dotAmber : dotOff;
        DotRailHtml.BorderBrush = _cgHtmlOn ? borderOn : borderOff;
        WinHtmlDot.Background = _cgHtmlOn ? dotAmber : dotOff;
        CgHtmlToggleBtn.Content = _cgHtmlOn ? "● İMSAKİYE AL (ON-AIR)" : "● İMSAKİYE VER";
        CgHtmlToggleBtn.Background = _cgHtmlOn ? new SolidColorBrush(Color.FromRgb(198, 40, 40)) : onGreen;
        CgHtmlStatusText.Text = string.IsNullOrEmpty(g.HtmlStatus) ? (_cgHtmlOn ? "YAYINDA" : "Kapalı") : g.HtmlStatus;

        // Hardware-Console DSK Keyer Switches (Clean human-friendly names, always aligned, 1-click toggle ON/OFF!)
        static string FriendlyLogoName(string? logoFile)
        {
            string f = Path.GetFileNameWithoutExtension(logoFile ?? "").Trim();
            if (string.IsNullOrEmpty(f)) return "Logo";
            if (f.Contains("Canli", StringComparison.OrdinalIgnoreCase)) return "Logo • Canlı";
            if (f.Contains("Reklam", StringComparison.OrdinalIgnoreCase)) return "Logo • Reklam";
            if (f.Contains("Tekrar", StringComparison.OrdinalIgnoreCase)) return "Logo • Tekrar";
            if (f.Contains("Semerkand", StringComparison.OrdinalIgnoreCase)) return "Logo • Normal";
            return f.Length > 14 ? f.Substring(0, 14) + "…" : f;
        }

        var offBg = IsLightTheme ? new SolidColorBrush(Color.FromRgb(233, 239, 247)) : new SolidColorBrush(Color.FromRgb(19, 28, 44));
        var offBorder = IsLightTheme ? new SolidColorBrush(Color.FromRgb(176, 190, 208)) : new SolidColorBrush(Color.FromRgb(34, 50, 76));
        var offFg = IsLightTheme ? new SolidColorBrush(Color.FromRgb(71, 85, 105)) : new SolidColorBrush(Color.FromRgb(126, 145, 174));

        void StyleKeyer(Button btn, bool on, string label, Color darkBg, Color darkBorder, Color darkFg, Color lightBg, Color lightBorder, Color lightFg)
        {
            btn.Visibility = Visibility.Visible;
            btn.Content = on ? $"●  {label}   ✕" : $"○  {label}";
            btn.Background = on ? new SolidColorBrush(IsLightTheme ? lightBg : darkBg) : offBg;
            btn.BorderBrush = on ? new SolidColorBrush(IsLightTheme ? lightBorder : darkBorder) : offBorder;
            btn.Foreground = on ? new SolidColorBrush(IsLightTheme ? lightFg : darkFg) : offFg;
            btn.BorderThickness = on ? new Thickness(3, 1, 1, 1) : new Thickness(1);
        }

        StyleKeyer(QuickOffLogoBtn, _cgLogoOn, _cgLogoOn ? FriendlyLogoName(g.LogoFile) : "Logo",
            Color.FromRgb(14, 46, 32), Color.FromRgb(34, 197, 94), Color.FromRgb(187, 247, 208),
            Color.FromRgb(220, 252, 231), Color.FromRgb(22, 163, 74), Color.FromRgb(20, 83, 45));

        string banLabel = "Bant";
        if (_cgBannerOn && !string.IsNullOrWhiteSpace(g.BannerFile))
        {
            string bf = Path.GetFileNameWithoutExtension(g.BannerFile);
            banLabel = bf.Length > 14 ? "Bant • " + bf.Substring(0, 12) + "…" : "Bant • " + bf;
        }
        StyleKeyer(QuickOffBannerBtn, _cgBannerOn, banLabel,
            Color.FromRgb(46, 20, 74), Color.FromRgb(192, 132, 252), Color.FromRgb(243, 232, 255),
            Color.FromRgb(243, 232, 255), Color.FromRgb(147, 51, 234), Color.FromRgb(88, 28, 135));

        StyleKeyer(QuickOffSubtitleBtn, _cgSubtitleOn, "Altyazı",
            Color.FromRgb(12, 49, 64), Color.FromRgb(34, 211, 238), Color.FromRgb(207, 250, 254),
            Color.FromRgb(207, 250, 254), Color.FromRgb(8, 145, 178), Color.FromRgb(22, 78, 99));

        StyleKeyer(QuickOffClockBtn, _cgClockOn, "Saat",
            Color.FromRgb(10, 48, 44), Color.FromRgb(52, 211, 153), Color.FromRgb(209, 250, 229),
            Color.FromRgb(204, 251, 241), Color.FromRgb(13, 148, 136), Color.FromRgb(17, 94, 89));

        StyleKeyer(QuickOffHtmlBtn, _cgHtmlOn, "İmsakiye",
            Color.FromRgb(58, 34, 12), Color.FromRgb(245, 158, 11), Color.FromRgb(254, 243, 199),
            Color.FromRgb(254, 243, 199), Color.FromRgb(217, 119, 6), Color.FromRgb(146, 64, 14));

        int activeCgCount = (_cgLogoOn ? 1 : 0) + (_cgBannerOn ? 1 : 0) + (_cgSubtitleOn ? 1 : 0) + (_cgClockOn ? 1 : 0) + (_cgHtmlOn ? 1 : 0);
        ActiveCgQuickStrip.Visibility = Visibility.Visible;
        BtnTurnOffAllCg.Visibility = activeCgCount >= 2 ? Visibility.Visible : Visibility.Collapsed;
        BtnTurnOffAllCg.Background = (Brush)Application.Current.Resources["DangerSoftBg"];
        BtnTurnOffAllCg.BorderBrush = (Brush)Application.Current.Resources["DangerSoftBorder"];
        BtnTurnOffAllCg.Foreground = (Brush)Application.Current.Resources["DangerSoftFg"];

        HighlightLogoPreset(g.LogoFile);
    }

    private void HighlightLogoPreset(string activeFile)
    {
        _lastLogoFileForTheme = activeFile ?? "";
        UpdateLogoPresetHighlights(_lastLogoFileForTheme);
    }

    private void UpdateLogoPresetHighlights(string activeFile)
    {
        string fn = Path.GetFileName(activeFile ?? "");
        var res = Application.Current.Resources;
        var activeBg = new SolidColorBrush(Color.FromRgb(21, 101, 192));
        var idleBg = (Brush)res["BtnBg"];
        var idleFg = (Brush)res["TextPrimary"];

        foreach (var b in new[] { PresetLogoNormalBtn, PresetLogoCanliBtn, PresetLogoReklamBtn, PresetLogoTekrarBtn })
        {
            bool match = !string.IsNullOrEmpty(fn) && string.Equals(fn, b.Tag?.ToString(), StringComparison.OrdinalIgnoreCase);
            b.Background = match ? activeBg : idleBg;
            b.Foreground = match ? Brushes.White : idleFg;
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
                    CgHtmlOffsetXBox.Text = st.Html.OffsetX.ToString();
                    CgHtmlOffsetYBox.Text = st.Html.OffsetY.ToString();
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
        finally { _cgUpdatingUi = false; }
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
            string t = Path.GetFileName(selectFile);
            var m = _logoFiles.FirstOrDefault(x => x.FileName.Equals(t, StringComparison.OrdinalIgnoreCase));
            if (m != null) CgLogoListBox.SelectedItem = m;
        }
    }

    private async Task RefreshBannerFilesInternalAsync(string directory, string? selectFile = null)
    {
        var resp = await _rpc.CallAsync("graphics.list_banners", new { directory });
        if (!resp.Ok || !resp.Result.TryGetProperty("files", out var filesEl)) return;
        var list = JsonSerializer.Deserialize<List<LogoFileDto>>(filesEl.GetRawText()) ?? new();
        _bannerFiles.Clear();
        foreach (var f in list) _bannerFiles.Add(f);
        ApplyBannerLocalFilter();
        if (!string.IsNullOrEmpty(selectFile))
        {
            string t = Path.GetFileName(selectFile);
            var m = _filteredBannerFiles.FirstOrDefault(x => x.FileName.Equals(t, StringComparison.OrdinalIgnoreCase));
            if (m != null) CgBannerListBox.SelectedItem = m;
        }
        else if (_filteredBannerFiles.Count > 0 && CgBannerListBox.SelectedItem == null)
        {
            CgBannerListBox.SelectedIndex = 0;
        }
    }

    private async void RefreshLogosBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        _cgUpdatingUi = true;
        try { await RefreshLogoFilesInternalAsync(CgLogoDirBox.Text.Trim(), (CgLogoListBox.SelectedItem as LogoFileDto)?.FileName); }
        finally { _cgUpdatingUi = false; }
    }

    private async void LogoPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || sender is not Button btn || btn.Tag is not string fn) return;
        _cgUpdatingUi = true;
        try
        {
            var m = _logoFiles.FirstOrDefault(x => x.FileName.Equals(fn, StringComparison.OrdinalIgnoreCase));
            if (m != null) CgLogoListBox.SelectedItem = m;
        }
        finally { _cgUpdatingUi = false; }
        await SendLogoUpdateAsync(fn, null);
    }

    private async void QuickLogoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgLogoOn;
        string? file = (CgLogoListBox.SelectedItem as LogoFileDto)?.FileName;
        if (next && string.IsNullOrEmpty(file)) file = "Semerkand_Tv_Logo_Corner_HD.mov";
        await SendLogoUpdateAsync(file, next);
    }

    private async void ApplyLogoBtn_Click(object sender, RoutedEventArgs e) =>
        await SendLogoUpdateAsync((CgLogoListBox.SelectedItem as LogoFileDto)?.FileName, null);

    private async Task SendLogoUpdateAsync(string? filePathOverride, bool? enabledOverride)
    {
        int.TryParse(CgLogoOffsetXBox.Text.Trim(), out int ox);
        int.TryParse(CgLogoOffsetYBox.Text.Trim(), out int oy);
        if (!double.TryParse(CgLogoOpacityBox.Text.Trim(), out double op)) op = 100.0;
        if (!int.TryParse(CgLogoFadeBox.Text.Trim(), out int fade)) fade = 400;
        var p = new Dictionary<string, object>
        {
            ["logo_directory"] = CgLogoDirBox.Text.Trim(),
            ["offset_x"] = ox, ["offset_y"] = oy,
            ["opacity"] = Math.Clamp(op / 100.0, 0.0, 1.0), ["fade_ms"] = Math.Clamp(fade, 0, 5000)
        };
        if (!string.IsNullOrEmpty(filePathOverride)) p["file_path"] = filePathOverride;
        if (enabledOverride.HasValue) p["enabled"] = enabledOverride.Value;
        await _rpc.CallAsync("graphics.set_logo", p);
    }

    private async void RefreshBannersBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        await RefreshBannerFilesInternalAsync(CgBannerDirBox.Text.Trim(), (CgBannerListBox.SelectedItem as LogoFileDto)?.FileName);
    }

    private async void CgBannerListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await SendBannerUpdateAsync(true, true);
    private async void PlayBannerOnceBtn_Click(object sender, RoutedEventArgs e) => await SendBannerUpdateAsync(true, true);

    private async void QuickBannerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgBannerOn;
        if (next && CgBannerListBox.SelectedItem == null)
        {
            await OpenToolWindowAsync("BANNER");
            return;
        }
        await SendBannerUpdateAsync(next, next);
    }

    private async Task SendBannerUpdateAsync(bool? enabledOverride, bool restart)
    {
        int.TryParse(CgBannerOffsetXBox.Text.Trim(), out int ox);
        int.TryParse(CgBannerOffsetYBox.Text.Trim(), out int oy);
        if (!double.TryParse(CgBannerOpacityBox.Text.Trim(), out double op)) op = 100.0;
        string? file = (CgBannerListBox.SelectedItem as LogoFileDto)?.FileName;
        var p = new Dictionary<string, object>
        {
            ["banner_directory"] = CgBannerDirBox.Text.Trim(),
            ["loop"] = CgBannerLoopCheck.IsChecked == true,
            ["offset_x"] = ox, ["offset_y"] = oy,
            ["opacity"] = Math.Clamp(op / 100.0, 0.0, 1.0), ["restart"] = restart
        };
        if (!string.IsNullOrEmpty(file)) p["file_path"] = file;
        if (enabledOverride.HasValue) p["enabled"] = enabledOverride.Value;
        await _rpc.CallAsync("graphics.set_banner", p);
    }

    private async void SubtitleThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string pair) return;
        var parts = pair.Split('|');
        if (parts.Length == 2)
        {
            CgSubtitleBgColorBox.Text = parts[0];
            CgSubtitleTextColorBox.Text = parts[1];
            if (_rpc.IsConnected && _cgSubtitleOn) await SendSubtitleUpdateAsync(null);
        }
    }

    private async void QuickSubtitleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgSubtitleOn;
        if (next && string.IsNullOrWhiteSpace(CgSubtitleTextBox.Text))
        {
            await OpenToolWindowAsync("SUBTITLE");
            return;
        }
        await SendSubtitleUpdateAsync(next);
    }

    private async void ApplySubtitleBtn_Click(object sender, RoutedEventArgs e) => await SendSubtitleUpdateAsync(null);

    private async Task SendSubtitleUpdateAsync(bool? enabledOverride)
    {
        if (!int.TryParse(CgSubtitleSpeedBox.Text.Trim(), out int spd)) spd = 140;
        if (!int.TryParse(CgSubtitleHeightBox.Text.Trim(), out int bh)) bh = 68;
        if (!int.TryParse(CgSubtitleYBox.Text.Trim(), out int y)) y = 985;
        if (!int.TryParse(CgSubtitleSizeBox.Text.Trim(), out int fsz)) fsz = 36;
        if (!double.TryParse(CgSubtitleBgOpacityBox.Text.Trim(), out double bgOp)) bgOp = 95.0;
        var p = new Dictionary<string, object>
        {
            ["text"] = CgSubtitleTextBox.Text.Trim(),
            ["scroll_enabled"] = CgSubtitleScrollCheck.IsChecked == true,
            ["scroll_speed"] = Math.Clamp(spd, 20, 600),
            ["bar_height"] = Math.Clamp(bh, 24, 300),
            ["y"] = Math.Clamp(y, 0, 1050),
            ["font_family"] = string.IsNullOrWhiteSpace(CgSubtitleFontCombo.Text) ? "Segoe UI" : CgSubtitleFontCombo.Text.Trim(),
            ["font_size"] = Math.Clamp(fsz, 14, 160),
            ["bold"] = CgSubtitleBoldCheck.IsChecked == true,
            ["bg_color"] = string.IsNullOrWhiteSpace(CgSubtitleBgColorBox.Text) ? "#FFFFFF" : CgSubtitleBgColorBox.Text.Trim(),
            ["bg_opacity"] = Math.Clamp(bgOp / 100.0, 0.0, 1.0),
            ["text_color"] = string.IsNullOrWhiteSpace(CgSubtitleTextColorBox.Text) ? "#0F172A" : CgSubtitleTextColorBox.Text.Trim()
        };
        if (enabledOverride.HasValue) p["enabled"] = enabledOverride.Value;
        await _rpc.CallAsync("graphics.set_subtitle", p);
    }

    private async void ClockCornerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string coords) return;
        var parts = coords.Split(',');
        if (parts.Length == 2)
        {
            CgClockXBox.Text = parts[0];
            CgClockYBox.Text = parts[1];
            if (_rpc.IsConnected) await SendClockUpdateAsync(null);
        }
    }

    private async void QuickClockBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        await SendClockUpdateAsync(!_cgClockOn);
    }

    private async void ApplyClockBtn_Click(object sender, RoutedEventArgs e) => await SendClockUpdateAsync(null);

    private async Task SendClockUpdateAsync(bool? enabledOverride)
    {
        if (!int.TryParse(CgClockXBox.Text.Trim(), out int x)) x = 1665;
        if (!int.TryParse(CgClockYBox.Text.Trim(), out int y)) y = 250;
        if (!int.TryParse(CgClockSizeBox.Text.Trim(), out int sz)) sz = 38;
        var p = new Dictionary<string, object>
        {
            ["x"] = x, ["y"] = y,
            ["font_family"] = string.IsNullOrWhiteSpace(CgClockFontCombo.Text) ? "Segoe UI" : CgClockFontCombo.Text.Trim(),
            ["font_size"] = Math.Clamp(sz, 14, 200),
            ["bold"] = CgClockBoldCheck.IsChecked == true,
            ["format"] = (CgClockFormatCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "HH:mm:ss",
            ["text_color"] = string.IsNullOrWhiteSpace(CgClockColorBox.Text) ? "#FFFFFF" : CgClockColorBox.Text.Trim(),
            ["box_enabled"] = CgClockBoxCheck.IsChecked == true,
            ["shadow_enabled"] = CgClockShadowCheck.IsChecked == true
        };
        if (enabledOverride.HasValue) p["enabled"] = enabledOverride.Value;
        await _rpc.CallAsync("graphics.set_clock", p);
    }

    private async void QuickHtmlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        bool next = !_cgHtmlOn;
        if (next && string.IsNullOrWhiteSpace(CgHtmlUrlBox.Text))
        {
            await OpenToolWindowAsync("IMSAKIYE");
            return;
        }
        await SendHtmlUpdateAsync(next, false);
    }

    private async void ApplyHtmlBtn_Click(object sender, RoutedEventArgs e) => await SendHtmlUpdateAsync(null, true);
    private async void ReloadHtmlBtn_Click(object sender, RoutedEventArgs e) => await _rpc.CallAsync("graphics.reload_html");

    private async Task SendHtmlUpdateAsync(bool? enabledOverride, bool forceReload)
    {
        int.TryParse(CgHtmlOffsetXBox.Text.Trim(), out int ox);
        int.TryParse(CgHtmlOffsetYBox.Text.Trim(), out int oy);
        if (!double.TryParse(CgHtmlOpacityBox.Text.Trim(), out double op)) op = 100.0;
        if (!int.TryParse(CgHtmlFadeBox.Text.Trim(), out int fade)) fade = 400;
        var p = new Dictionary<string, object>
        {
            ["url"] = CgHtmlUrlBox.Text.Trim(),
            ["offset_x"] = ox,
            ["offset_y"] = oy,
            ["opacity"] = Math.Clamp(op / 100.0, 0.0, 1.0),
            ["fade_ms"] = Math.Clamp(fade, 0, 5000),
            ["reload"] = forceReload
        };
        if (enabledOverride.HasValue) p["enabled"] = enabledOverride.Value;
        await _rpc.CallAsync("graphics.set_html", p);
    }
}
