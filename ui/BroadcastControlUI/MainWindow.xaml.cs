using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow : Window
{
    private readonly bool _isSingleChannel;
    private readonly bool _singleIsWay;
    private readonly ChannelDeckControl? _hdDeck;
    private readonly ChannelDeckControl? _wayDeck;
    private ChannelDeckControl PrimaryDeck => _hdDeck ?? _wayDeck!;

    private string _viewMode = "HD"; // "HD" | "WAY" | "SPLIT"
    private string _activeDrawer = ""; // "" | "TRANSFERS" | "DISK"
    private double _lastDrawerWidth = 490;
    private bool _loadingDiskUi = true;

    // Unified Transfer Center state (single source of truth for HD + WAY!)
    private readonly ObservableCollection<TransferMonitorItemDto> _transferVisible = new();
    private List<TransferMonitorItemDto> _transferAll = new();
    private string _trfChannelFilter = "ALL"; // "ALL" | "HD" | "WAY"
    private string _trfStatusFilter = "ALL";  // "ALL" | "ACTIVE" | "ERROR" | "DONE"
    private readonly Dictionary<long, string> _seenTransferStates = new();
    private bool _transferInitialSeedDone;
    private bool _transferPollBusy;
    private int _animPhase;

    private readonly DispatcherTimer _transferPollTimer;
    private readonly DispatcherTimer _transferAnimTimer;
    private readonly DispatcherTimer _cardPulseTimer;
    private readonly DispatcherTimer _autoDiskTimer;
    private bool _autoDiskBusy;
    private int _cardAnimStep;
    private bool _hdCardFault;
    private bool _wayCardFault;
    private bool _hdCardOnAir;
    private bool _wayCardOnAir;

    public MainWindow()
    {
        InitializeComponent();

        _isSingleChannel = ControllerSettings.SingleChannelMode;
        _singleIsWay = ControllerSettings.IsWayProfile;

        if (!_isSingleChannel || !_singleIsWay)
        {
            _hdDeck = new ChannelDeckControl("hd");
            HdDeckHost.Content = _hdDeck;
            _hdDeck.StatusChanged += Deck_StatusChanged;
            _hdDeck.OpenShellPanelRequested += OpenShellDrawer;
            _hdDeck.TransfersUpdatedByDeck += () => _ = RefreshUnifiedTransfersAsync();
        }
        if (!_isSingleChannel || _singleIsWay)
        {
            _wayDeck = new ChannelDeckControl("way");
            WayDeckHost.Content = _wayDeck;
            _wayDeck.StatusChanged += Deck_StatusChanged;
            _wayDeck.OpenShellPanelRequested += OpenShellDrawer;
            _wayDeck.TransfersUpdatedByDeck += () => _ = RefreshUnifiedTransfersAsync();
        }

        ShellTransferGrid.ItemsSource = _transferVisible;

        if (_isSingleChannel)
        {
            // Standalone single-channel window: show ONLY this channel (zero clutter from other channel!)
            ViewModeSegmentBorder.Visibility = Visibility.Collapsed;
            TrfChannelFilterBar.Visibility = Visibility.Collapsed;
            TrfColChannel.Visibility = Visibility.Collapsed;

            if (_singleIsWay)
            {
                Title = "Semerkand-WAY [WAY • SDI 2] — Yayın Playout Kontrol Merkezi";
                BtnSwitchHd.Visibility = Visibility.Collapsed;
                DiskHdCard.Visibility = Visibility.Collapsed;
                ShellTransferHeaderTitle.Text = "🚀 Dosya Transferleri (Semerkand WAY)";
                _trfChannelFilter = "WAY";
                SetViewMode("WAY");
            }
            else
            {
                Title = "Semerkand-TV [HD • SDI 1] — Yayın Playout Kontrol Merkezi";
                BtnSwitchWay.Visibility = Visibility.Collapsed;
                DiskWayCard.Visibility = Visibility.Collapsed;
                ShellTransferHeaderTitle.Text = "🚀 Dosya Transferleri (Semerkand HD)";
                _trfChannelFilter = "HD";
                SetViewMode("HD");
            }
        }
        else
        {
            Title = "Semerkand Yayın Merkezi — Çift Kanal Playout (HD + WAY)";
            SetViewMode(_singleIsWay ? "WAY" : "HD");
        }

        // Sync initial global top-bar toggles from primary active channel settings
        SyncShellTopControlsFromSettings();
        LoadDiskAutoSettingsToUi();

        _transferAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _transferAnimTimer.Tick += (_, _) =>
        {
            _animPhase = (_animPhase + 1) % 6;
            double op = _animPhase switch { 0 => 1.0, 1 => 0.85, 2 => 0.55, 3 => 0.35, 4 => 0.55, _ => 0.85 };
            TrfAnimDot.Opacity = op;
            ShellTransferBtnDot.Opacity = op;
        };

        _transferPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _transferPollTimer.Tick += async (_, _) => await RefreshUnifiedTransfersAsync();

        // Smooth card tally animation: gentle ON-AIR dot breath + full-card red flash when OFFLINE/ALARM!
        _cardPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _cardPulseTimer.Tick += (_, _) => UpdateChannelCardAnimations();

        // Automatic safe disk cleanup check every 15 minutes (only acts if user enabled AutoDiskCleanupEnabled!)
        _autoDiskTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _autoDiskTimer.Tick += async (_, _) => await CheckAutoDiskCleanupAsync();

        Loaded += async (_, _) =>
        {
            // Ensure restored window size & position NEVER push the title bar (minimize/maximize/close) off-screen
            var wa = SystemParameters.WorkArea;
            if (Width > wa.Width - 24) Width = Math.Max(MinWidth, wa.Width - 24);
            if (Height > wa.Height - 24) Height = Math.Max(MinHeight, wa.Height - 24);
            if (WindowState == WindowState.Normal)
            {
                if (Top < wa.Top) Top = wa.Top + 8;
                if (Left < wa.Left) Left = wa.Left + 8;
            }

            // Start all active channel decks immediately, even if one tab is collapsed!
            if (_hdDeck != null) _ = _hdDeck.StartChannelAsync();
            if (_wayDeck != null) _ = _wayDeck.StartChannelAsync();
            _transferPollTimer.Start();
            _cardPulseTimer.Start();
            _autoDiskTimer.Start();
            await RefreshUnifiedTransfersAsync();
            UpdateDiskPanelMetrics();

            if (ControllerSettings.OpenEngineSettingsOnLaunch)
            {
                await Task.Delay(500);
                await PrimaryDeck.OpenEngineSettingsTabAsync();
            }
        };

        Closed += (_, _) =>
        {
            _transferPollTimer.Stop();
            _transferAnimTimer.Stop();
            _cardPulseTimer.Stop();
            _autoDiskTimer.Stop();
            _hdDeck?.Shutdown();
            _wayDeck?.Shutdown();
        };
    }

    // =========================================================================
    // 1. CHANNEL VIEW MODE (HD | WAY | SIDE-BY-SIDE) & LIVE TOP PILLS
    // =========================================================================

    private void ViewModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode)
            SetViewMode(mode);
    }

    private void SetViewMode(string mode)
    {
        _viewMode = mode;

        if (mode == "HD")
        {
            HdDeckHost.Visibility = Visibility.Visible;
            WayDeckHost.Visibility = Visibility.Collapsed;
            DualChannelSplitter.Visibility = Visibility.Collapsed;
            HdColDef.Width = new GridLength(1, GridUnitType.Star);
            SplitColDef.Width = new GridLength(0);
            WayColDef.Width = new GridLength(0);
        }
        else if (mode == "WAY")
        {
            HdDeckHost.Visibility = Visibility.Collapsed;
            WayDeckHost.Visibility = Visibility.Visible;
            DualChannelSplitter.Visibility = Visibility.Collapsed;
            HdColDef.Width = new GridLength(0);
            SplitColDef.Width = new GridLength(0);
            WayColDef.Width = new GridLength(1, GridUnitType.Star);
        }
        else // SPLIT (Yan Yana)
        {
            HdDeckHost.Visibility = Visibility.Visible;
            WayDeckHost.Visibility = Visibility.Visible;
            DualChannelSplitter.Visibility = Visibility.Visible;
            HdColDef.Width = new GridLength(1, GridUnitType.Star);
            SplitColDef.Width = GridLength.Auto;
            WayColDef.Width = new GridLength(1, GridUnitType.Star);
        }

        var res = Application.Current.Resources;
        var idleFg = (Brush)res["TextPrimary"];
        var activeBg = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        var wayActiveBg = new SolidColorBrush(Color.FromRgb(147, 51, 234));

        ModeHdBtn.Background = mode == "HD" ? activeBg : Brushes.Transparent;
        ModeHdBtn.Foreground = mode == "HD" ? Brushes.White : idleFg;
        ModeWayBtn.Background = mode == "WAY" ? wayActiveBg : Brushes.Transparent;
        ModeWayBtn.Foreground = mode == "WAY" ? Brushes.White : idleFg;
        ModeSplitBtn.Background = mode == "SPLIT" ? activeBg : Brushes.Transparent;
        ModeSplitBtn.Foreground = mode == "SPLIT" ? Brushes.White : idleFg;

        var subtle = (Brush)res["BorderSubtle"];
        PillHdBorder.BorderBrush = (mode == "HD" || mode == "SPLIT")
            ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
            : subtle;
        PillWayBorder.BorderBrush = (mode == "WAY" || mode == "SPLIT")
            ? new SolidColorBrush(Color.FromRgb(168, 85, 247))
            : subtle;
    }

    private void Deck_StatusChanged(ChannelDeckControl deck)
    {
        bool isWay = deck.IsWayChannel;
        var dot = isWay ? PillWayDot : PillHdDot;
        var stateTxt = isWay ? PillWayStateText : PillHdStateText;
        var rem = isWay ? PillWayRemText : PillHdRemText;
        var clip = isWay ? PillWayClipText : PillHdClipText;

        bool isFault = !deck.IsEngineConnected || deck.HasActiveAlarm;
        bool isOnAir = deck.IsEngineConnected && deck.IsOnAir && !deck.HasActiveAlarm;

        if (isWay) { _wayCardFault = isFault; _wayCardOnAir = isOnAir; }
        else { _hdCardFault = isFault; _hdCardOnAir = isOnAir; }

        if (!deck.IsEngineConnected)
        {
            dot.Fill = Brushes.White;
            stateTxt.Text = "BAĞLANTI YOK";
            rem.Text = "OFFLINE";
            clip.Text = $"{deck.Settings.EngineHost}:{deck.Settings.EnginePort}";
        }
        else if (deck.HasActiveAlarm)
        {
            dot.Fill = new SolidColorBrush(Color.FromRgb(254, 240, 138));
            stateTxt.Text = "⚠ ALARM";
            rem.Text = deck.RemainingTcText;
            clip.Text = deck.ActiveClipTitle;
        }
        else if (deck.IsLiveOnAir)
        {
            dot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            stateTxt.Text = "CANLI (SDI)";
            rem.Text = deck.RemainingTcText;
            clip.Text = deck.ActiveClipTitle;
        }
        else if (deck.IsOnAir)
        {
            dot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            stateTxt.Text = "YAYINDA";
            rem.Text = deck.RemainingTcText;
            clip.Text = deck.ActiveClipTitle;
        }
        else
        {
            dot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            stateTxt.Text = deck.TransportState == "PAUSED" ? "DURAKLAT" : "HAZIR";
            rem.Text = deck.RemainingTcText;
            clip.Text = deck.ActiveClipTitle;
        }

        ApplyChannelCardVisual(isWay);

        if (_activeDrawer == "DISK")
            UpdateDiskPanelMetrics();
    }

    private void UpdateChannelCardAnimations()
    {
        _cardAnimStep = (_cardAnimStep + 1) % 4;
        if (_hdDeck != null) ApplyChannelCardVisual(isWay: false);
        if (_wayDeck != null) ApplyChannelCardVisual(isWay: true);
    }

    private void ApplyChannelCardVisual(bool isWay)
    {
        var border = isWay ? PillWayBorder : PillHdBorder;
        var dot = isWay ? PillWayDot : PillHdDot;
        var stateTxt = isWay ? PillWayStateText : PillHdStateText;
        var remTxt = isWay ? PillWayRemText : PillHdRemText;
        var clipTxt = isWay ? PillWayClipText : PillHdClipText;

        bool fault = isWay ? _wayCardFault : _hdCardFault;
        bool onAir = isWay ? _wayCardOnAir : _hdCardOnAir;
        bool flashBright = (_cardAnimStep % 2) == 0;

        if (fault)
        {
            // ENTIRE CARD FLASHES VIVID RED ON FAULT / OFFLINE / ALARM!
            border.Background = flashBright
                ? new SolidColorBrush(Color.FromRgb(220, 38, 38))   // Vivid Red
                : new SolidColorBrush(Color.FromRgb(127, 29, 29));  // Deep Crimson
            border.BorderBrush = flashBright
                ? new SolidColorBrush(Color.FromRgb(254, 202, 202))
                : new SolidColorBrush(Color.FromRgb(239, 68, 68));
            dot.Opacity = 1.0;
            stateTxt.Foreground = new SolidColorBrush(Color.FromRgb(254, 240, 138));
            remTxt.Foreground = Brushes.White;
            clipTxt.Foreground = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            return;
        }

        // Healthy normal card appearance + subtle breathing dot when ON-AIR
        var res = Application.Current.Resources;
        bool isFocused = isWay ? (_viewMode is "WAY" or "SPLIT") : (_viewMode is "HD" or "SPLIT");
        border.Background = (Brush)res["BgCard"];
        border.BorderBrush = isFocused
            ? (isWay ? new SolidColorBrush(Color.FromRgb(168, 85, 247)) : new SolidColorBrush(Color.FromRgb(59, 130, 246)))
            : (Brush)res["BorderSubtle"];

        dot.Opacity = onAir ? (_cardAnimStep switch { 0 => 1.0, 1 => 0.72, 2 => 0.45, _ => 0.72 }) : 1.0;
        stateTxt.Foreground = onAir
            ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
            : new SolidColorBrush(Color.FromRgb(245, 158, 11));
        remTxt.Foreground = (Brush)res["TextPrimary"];
        clipTxt.Foreground = (Brush)res["TextMuted"];
    }

    // =========================================================================
    // 2. GLOBAL THEME / LANGUAGE / ALARM SYNC ACROSS BOTH CHANNELS
    // =========================================================================

    private void SyncShellTopControlsFromSettings()
    {
        bool light = string.Equals(PrimaryDeck.Settings.Theme, "LIGHT", StringComparison.OrdinalIgnoreCase);
        bool en = string.Equals(PrimaryDeck.Settings.Language, "EN", StringComparison.OrdinalIgnoreCase);
        bool soundOn = PrimaryDeck.Settings.AlarmSoundEnabled;

        var res = Application.Current.Resources;
        var idleFg = (Brush)res["TextPrimary"];
        var activeBg = new SolidColorBrush(Color.FromRgb(37, 99, 235));

        ShellThemeDarkBtn.Background = light ? Brushes.Transparent : activeBg;
        ShellThemeDarkBtn.Foreground = light ? idleFg : Brushes.White;
        ShellThemeLightBtn.Background = light ? activeBg : Brushes.Transparent;
        ShellThemeLightBtn.Foreground = light ? Brushes.White : idleFg;

        ShellLangTrBtn.Background = en ? Brushes.Transparent : activeBg;
        ShellLangTrBtn.Foreground = en ? idleFg : Brushes.White;
        ShellLangEnBtn.Background = en ? activeBg : Brushes.Transparent;
        ShellLangEnBtn.Foreground = en ? Brushes.White : idleFg;

        ShellAlarmSoundBtn.Content = soundOn ? "🔔" : "🔕";
        ShellAlarmSoundBtn.ToolTip = soundOn ? "Sesli Alarm: AÇIK (Kapatmak için tıklayın)" : "Sesli Alarm: KAPALI (Açmak için tıklayın)";
    }

    private void ShellThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string theme) return;
        _hdDeck?.ApplyExternalTheme(theme);
        _wayDeck?.ApplyExternalTheme(theme);
        SyncShellTopControlsFromSettings();
        SetViewMode(_viewMode);
        ShellTransferGrid.Items.Refresh();
    }

    private void ShellLangBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string lang) return;
        _hdDeck?.ApplyExternalLanguage(lang);
        _wayDeck?.ApplyExternalLanguage(lang);
        SyncShellTopControlsFromSettings();
    }

    private void ShellAlarmSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        bool next = !PrimaryDeck.Settings.AlarmSoundEnabled;
        _hdDeck?.ApplyExternalAlarmSound(next);
        _wayDeck?.ApplyExternalAlarmSound(next);
        SyncShellTopControlsFromSettings();
    }

    // =========================================================================
    // 3. SHARED SHELL DRAWER (TRANSFERS OR DISK MANAGEMENT)
    // =========================================================================

    private void ToggleShellTransferDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDrawer == "TRANSFERS") CloseShellDrawer();
        else OpenShellDrawer("TRANSFERS");
    }

    private void ToggleShellDiskDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDrawer == "DISK") CloseShellDrawer();
        else OpenShellDrawer("DISK");
    }

    private void CloseShellDrawer_Click(object sender, RoutedEventArgs e) => CloseShellDrawer();

    private void OpenShellDrawer(string panelKey)
    {
        _activeDrawer = panelKey;
        ShellTransferPanel.Visibility = panelKey == "TRANSFERS" ? Visibility.Visible : Visibility.Collapsed;
        ShellDiskPanel.Visibility = panelKey == "DISK" ? Visibility.Visible : Visibility.Collapsed;
        ShellDrawerBorder.Visibility = Visibility.Visible;
        ShellDrawerSplitter.Visibility = Visibility.Visible;

        ClampShellDrawerWidth();

        if (panelKey == "TRANSFERS")
            _ = RefreshUnifiedTransfersAsync();
        else if (panelKey == "DISK")
            UpdateDiskPanelMetrics();
    }

    private void CloseShellDrawer()
    {
        if (ShellDrawerCol.Width.Value >= 200)
            _lastDrawerWidth = ShellDrawerCol.Width.Value;
        _activeDrawer = "";
        ShellDrawerBorder.Visibility = Visibility.Collapsed;
        ShellDrawerSplitter.Visibility = Visibility.Collapsed;
        ShellTransferPanel.Visibility = Visibility.Collapsed;
        ShellDiskPanel.Visibility = Visibility.Collapsed;
        ShellDrawerCol.Width = new GridLength(0);
    }

    private void ShellWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_activeDrawer))
            ClampShellDrawerWidth();
    }

    private void ClampShellDrawerWidth()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double minMain = Math.Max(440, w * 0.50);
        double maxDrawer = Math.Max(340, w - minMain - 10);
        double desired = ShellDrawerCol.Width.Value > 100 ? ShellDrawerCol.Width.Value : _lastDrawerWidth;
        ShellDrawerCol.Width = new GridLength(Math.Clamp(Math.Min(desired, maxDrawer), 340, Math.Max(340, maxDrawer)));
    }

    // =========================================================================
    // 4. SINGLE UNIFIED TRANSFER CENTER (HD + WAY, CONSOLIDATED TOTAL ETA!)
    // =========================================================================

    private OrchestratorApiService? ActiveOrch => _hdDeck?.Orchestrator ?? _wayDeck?.Orchestrator;

    private async Task RefreshUnifiedTransfersAsync()
    {
        var orch = ActiveOrch;
        if (orch == null || !orch.IsConfigured || _transferPollBusy) return;
        _transferPollBusy = true;
        try
        {
            // Single-channel mode fetches ONLY that channel; dual mode fetches BOTH HD + WAY!
            string? fetchChannel = _isSingleChannel ? PrimaryDeck.Settings.PlaylistChannelCode : null;
            var rawJobs = await orch.GetRecentTransfersAsync(channelCode: fetchChannel, limit: 200);
            if (!string.IsNullOrWhiteSpace(fetchChannel))
                rawJobs = rawJobs.Where(j => string.Equals(j.ChannelCode, fetchChannel, StringComparison.OrdinalIgnoreCase)).ToList();
            DateTime nowUtc = DateTime.UtcNow;
            DateTime cutoffUtc = nowUtc.AddHours(-24);
            string todayStr = DateTime.Today.ToString("yyyy-MM-dd");

            static bool IsRecentOrActive(OrchestratorTransferJobDto j, DateTime cutoff, string today)
            {
                if (j.Status is "COPYING" or "VERIFYING" or "QUEUED" or "CLAIMED" or "DEFERRED_ON_AIR")
                    return true;
                if (string.Equals(j.BroadcastDate, today, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (DateTimeOffset.TryParse(j.UpdatedAt, out var upd) && upd.UtcDateTime >= cutoff)
                    return true;
                if (DateTimeOffset.TryParse(j.CreatedAt, out var crt) && crt.UtcDateTime >= cutoff)
                    return true;
                return false;
            }

            // Keep latest job per (Channel + FileName) so HD and WAY can independently transfer the same clip cleanly!
            var latestPerChFile = rawJobs
                .GroupBy(j => $"{j.ChannelCode}|{j.TargetFileName}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Id).First())
                .Where(j => !string.Equals(j.Status, "ALREADY_EXISTS", StringComparison.OrdinalIgnoreCase))
                .Where(j => IsRecentOrActive(j, cutoffUtc, todayStr))
                .ToList();

            var items = new List<TransferMonitorItemDto>(latestPerChFile.Count);
            bool hdNewlyDone = false;
            bool wayNewlyDone = false;

            foreach (var j in latestPerChFile)
            {
                long totalBytes = j.TotalBytes > 0 ? j.TotalBytes : j.ExpectedSizeBytes;
                long copiedBytes = j.Status == "COMPLETED" && totalBytes > 0
                    ? totalBytes
                    : (j.BytesCopied > 0 ? j.BytesCopied : (totalBytes > 0 ? (long)(totalBytes * (j.ProgressPct / 100.0)) : 0));

                double elapsedSec = ComputeJobElapsedSeconds(j, nowUtc);
                double? etaSec = null;
                if (j.Status == "COPYING" && j.SpeedMbps >= 0.1 && totalBytes > copiedBytes)
                    etaSec = ((totalBytes - copiedBytes) / (1024.0 * 1024.0)) / j.SpeedMbps;

                var errInfo = TransferErrorCatalog.Classify(j.Status, j.LastError);
                var dto = new TransferMonitorItemDto
                {
                    JobId = j.Id,
                    ChannelCode = string.IsNullOrWhiteSpace(j.ChannelCode) ? "Semerkand_HD" : j.ChannelCode,
                    TargetDeviceId = j.TargetDeviceId ?? "",
                    TargetFileName = j.TargetFileName,
                    Status = j.Status,
                    ProgressPct = j.ProgressPct,
                    SpeedMbps = j.SpeedMbps,
                    BytesCopied = copiedBytes,
                    TotalBytes = totalBytes,
                    ElapsedSeconds = elapsedSec,
                    EtaSeconds = etaSec,
                    ErrorText = j.LastError ?? "",
                    RawError = j.LastError ?? "",
                    ErrorCode = errInfo.Code,
                    ErrorTitle = errInfo.ShortTitle,
                    ActionHint = errInfo.ActionHint,
                    SourcePathHint = j.SourcePathHint ?? "",
                    MamFileId = j.MamFileId,
                    AttemptCount = j.AttemptCount,
                    MaxAttempts = j.MaxAttempts,
                    UpdatedAt = j.UpdatedAt ?? "",
                    BroadcastDate = j.BroadcastDate
                };
                items.Add(dto);

                if (!_transferInitialSeedDone)
                {
                    _seenTransferStates[j.Id] = j.Status;
                }
                else
                {
                    _seenTransferStates.TryGetValue(j.Id, out string? prev);
                    if (!string.Equals(prev, j.Status, StringComparison.OrdinalIgnoreCase))
                    {
                        _seenTransferStates[j.Id] = j.Status;
                        if (j.Status == "COMPLETED")
                        {
                            if (dto.IsWay) wayNewlyDone = true;
                            else hdNewlyDone = true;
                        }
                    }
                }
            }
            _transferInitialSeedDone = true;

            // Active copying first -> Queued strictly top-to-bottom (JobId ASC) -> Errors -> Cancelled -> Done
            _transferAll = items
                .OrderBy(i => i.IsActive ? 0 : (i.IsQueued ? 1 : (i.IsError ? 2 : (i.IsCancelled ? 3 : 4))))
                .ThenBy(i => i.IsQueued ? i.JobId : -i.JobId)
                .Take(160)
                .ToList();

            // Update per-deck rail badges accurately for each active channel
            var hdItems = _transferAll.Where(i => !i.IsWay).ToList();
            var wayItems = _transferAll.Where(i => i.IsWay).ToList();
            _hdDeck?.UpdateRailTransferBadgeFromShell(hdItems.Count(i => i.IsActive || i.IsQueued), hdItems.Count(i => i.IsError));
            _wayDeck?.UpdateRailTransferBadgeFromShell(wayItems.Count(i => i.IsActive || i.IsQueued), wayItems.Count(i => i.IsError));

            RefreshTransferMetricsAndGrid();

            // Adaptive poll rate: 2s when active or drawer open, 6s when idle
            bool anyActiveGlobal = _transferAll.Any(i => i.IsActive || i.IsQueued);
            var targetInt = (anyActiveGlobal || _activeDrawer == "TRANSFERS") ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(6);
            if (_transferPollTimer.Interval != targetInt) _transferPollTimer.Interval = targetInt;

            if (hdNewlyDone && _hdDeck != null) _ = _hdDeck.NotifyTransferCompletedAsync();
            if (wayNewlyDone && _wayDeck != null) _ = _wayDeck.NotifyTransferCompletedAsync();
        }
        catch { }
        finally
        {
            _transferPollBusy = false;
        }
    }

    private void RefreshTransferMetricsAndGrid()
    {
        var scoped = _trfChannelFilter switch
        {
            "HD" => _transferAll.Where(i => !i.IsWay).ToList(),
            "WAY" => _transferAll.Where(i => i.IsWay).ToList(),
            _ => _transferAll
        };

        int activeCount = scoped.Count(i => i.IsActive);
        int queuedCount = scoped.Count(i => i.IsQueued);
        int doneCount = scoped.Count(i => i.IsDone);
        int errCount = scoped.Count(i => i.IsError);
        bool anyRunning = activeCount > 0 || queuedCount > 0;

        TrfKpiActive.Text = activeCount.ToString();
        TrfKpiQueued.Text = queuedCount.ToString();
        TrfKpiDone.Text = doneCount.ToString();
        TrfKpiError.Text = errCount.ToString();

        // Consolidated Speed + ACCURATE Total Remaining Time across ALL active + queued files!
        var activeSpeeds = scoped.Where(i => i.Status == "COPYING" && i.SpeedMbps >= 0.1).Select(i => i.SpeedMbps).ToList();
        double combinedSpeedMbps = activeSpeeds.Sum();

        var doneDurations = scoped.Where(i => i.IsDone && i.ElapsedSeconds > 0.2).Select(i => i.ElapsedSeconds).ToList();
        double avgDurSec = doneDurations.Count > 0 ? doneDurations.Average() : 0.0;

        var knownByteJobs = scoped.Where(i => i.TotalBytes > 0).Select(i => (double)i.TotalBytes).ToList();
        double avgKnownBytes = knownByteJobs.Count > 0 ? knownByteJobs.Average() : 0.0;

        double avgDoneSpeedMbps = scoped
            .Where(i => i.IsDone && i.ElapsedSeconds > 0.2 && i.TotalBytes > 0)
            .Select(i => (i.TotalBytes / (1024.0 * 1024.0)) / i.ElapsedSeconds)
            .DefaultIfEmpty(35.0) // realistic fallback for 202->206 45MB/s cap
            .Average();

        double effectiveThroughputMbps = combinedSpeedMbps >= 0.5 ? combinedSpeedMbps : avgDoneSpeedMbps;

        // Calculate remaining bytes for active + queued; estimate queued files with unknown size using avgKnownBytes!
        long knownRemainingBytes = 0;
        int unknownSizePendingCount = 0;
        long sumTotalBytes = 0;
        long sumCopiedBytes = 0;

        foreach (var it in scoped.Where(i => i.IsActive || i.IsQueued || i.IsDone))
        {
            if (it.TotalBytes > 0)
            {
                sumTotalBytes += it.TotalBytes;
                sumCopiedBytes += it.BytesCopied;
                if (it.IsActive || it.IsQueued)
                    knownRemainingBytes += Math.Max(0, it.TotalBytes - it.BytesCopied);
            }
            else if (it.IsActive || it.IsQueued)
            {
                unknownSizePendingCount++;
            }
        }

        double totalEtaSec = 0;
        if (anyRunning)
        {
            double estTotalRemBytes = knownRemainingBytes + (unknownSizePendingCount * avgKnownBytes);
            if (estTotalRemBytes > 0 && effectiveThroughputMbps >= 0.5)
                totalEtaSec = (estTotalRemBytes / (1024.0 * 1024.0)) / effectiveThroughputMbps;
            else if (avgDurSec > 0)
                totalEtaSec = (activeCount + queuedCount) * avgDurSec;
        }

        double overallPct = sumTotalBytes > 0
            ? Math.Clamp((sumCopiedBytes * 100.0) / sumTotalBytes, 0.0, 100.0)
            : (scoped.Count > 0 ? Math.Clamp((doneCount * 100.0) / scoped.Count, 0.0, 100.0) : 0.0);

        // Global Shell Top Bar Single Button Status (NO duplicate bars!)
        int globalRunning = _transferAll.Count(i => i.IsActive || i.IsQueued);
        int globalErr = _transferAll.Count(i => i.IsError);
        if (globalRunning > 0)
        {
            ShellTransferBtnDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            string etaShort = totalEtaSec > 0 ? $" • ~{TransferMonitorItemDto.FormatDuration(totalEtaSec)}" : "";
            ShellTransferBtnText.Text = $"🚀 Transfer ({globalRunning}{etaShort})";
            if (!_transferAnimTimer.IsEnabled) _transferAnimTimer.Start();
        }
        else if (globalErr > 0)
        {
            _transferAnimTimer.Stop();
            ShellTransferBtnDot.Opacity = 1.0;
            TrfAnimDot.Opacity = 1.0;
            ShellTransferBtnDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            ShellTransferBtnText.Text = $"🚀 Transfer (⚠ {globalErr})";
        }
        else
        {
            _transferAnimTimer.Stop();
            ShellTransferBtnDot.Opacity = 1.0;
            TrfAnimDot.Opacity = 1.0;
            ShellTransferBtnDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            ShellTransferBtnText.Text = "🚀 Transferler";
        }

        if (anyRunning)
        {
            TrfAnimDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            TrfOverallBar.IsIndeterminate = sumTotalBytes == 0 && activeCount > 0;
            if (!TrfOverallBar.IsIndeterminate) TrfOverallBar.Value = overallPct;
            TrfOverallPctText.Text = $"{overallPct:F0}%";
            TrfTotalEtaBadge.Visibility = Visibility.Visible;
            TrfTotalEtaText.Text = totalEtaSec > 0
                ? $"⏳ TOPLAM KALAN: ~{TransferMonitorItemDto.FormatDuration(totalEtaSec)}"
                : "⏳ TOPLAM KALAN: Hesaplanıyor...";

            string spd = combinedSpeedMbps >= 0.1 ? $"Hız: {combinedSpeedMbps:F1} MB/s" : "Hazırlanıyor...";
            string bytesPart = sumTotalBytes > 0 ? $" • {TransferMonitorItemDto.FormatBytes(sumCopiedBytes)} / {TransferMonitorItemDto.FormatBytes(sumTotalBytes)}" : "";
            TrfSummaryText.Text = $"⚡ {spd} • {activeCount + queuedCount} dosya kaldı{bytesPart}";
        }
        else
        {
            TrfAnimDot.Fill = errCount > 0
                ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                : (doneCount > 0 ? new SolidColorBrush(Color.FromRgb(34, 197, 94)) : new SolidColorBrush(Color.FromRgb(100, 116, 139)));
            TrfOverallBar.IsIndeterminate = false;
            TrfOverallBar.Value = doneCount > 0 ? 100.0 : 0.0;
            TrfOverallPctText.Text = doneCount > 0 ? "100%" : "0%";
            TrfTotalEtaBadge.Visibility = Visibility.Collapsed;
            TrfSummaryText.Text = scoped.Count == 0
                ? "Aktif transfer yok — HD ve WAY aktarımlarının tamamı burada tek ekrandan izlenir."
                : $"✓ {doneCount} dosya tamamlandı" + (avgDurSec > 0 ? $" • Ort. Süre: {TransferMonitorItemDto.FormatDuration(avgDurSec)}" : "");
        }

        // Apply status filter to grid while preserving selection
        long? prevSelId = (ShellTransferGrid.SelectedItem as TransferMonitorItemDto)?.JobId;
        IEnumerable<TransferMonitorItemDto> filtered = _trfStatusFilter switch
        {
            "ACTIVE" => scoped.Where(i => i.IsActive || i.IsQueued),
            "ERROR" => scoped.Where(i => i.IsError),
            "DONE" => scoped.Where(i => i.IsDone || i.IsCancelled),
            _ => scoped
        };

        _transferVisible.Clear();
        foreach (var it in filtered) _transferVisible.Add(it);

        if (prevSelId.HasValue)
        {
            var found = _transferVisible.FirstOrDefault(x => x.JobId == prevSelId.Value);
            if (found != null) ShellTransferGrid.SelectedItem = found;
        }
        UpdateTransferErrorBar(ShellTransferGrid.SelectedItem as TransferMonitorItemDto);
    }

    private void TrfChannelFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string ch) return;
        _trfChannelFilter = ch;

        var res = Application.Current.Resources;
        var idleBg = (Brush)res["BtnBg"];
        var idleFg = (Brush)res["TextPrimary"];

        TrfChAllBtn.Background = ch == "ALL" ? new SolidColorBrush(Color.FromRgb(29, 78, 216)) : idleBg;
        TrfChAllBtn.Foreground = ch == "ALL" ? Brushes.White : idleFg;
        TrfChHdBtn.Background = ch == "HD" ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : idleBg;
        TrfChHdBtn.Foreground = ch == "HD" ? Brushes.White : idleFg;
        TrfChWayBtn.Background = ch == "WAY" ? new SolidColorBrush(Color.FromRgb(147, 51, 234)) : idleBg;
        TrfChWayBtn.Foreground = ch == "WAY" ? Brushes.White : idleFg;

        RefreshTransferMetricsAndGrid();
    }

    private void TrfStatusFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string st) return;
        _trfStatusFilter = st;

        var res = Application.Current.Resources;
        var activeBg = new SolidColorBrush(Color.FromRgb(29, 78, 216));
        var idleBg = (Brush)res["BtnBg"];
        var idleFg = (Brush)res["TextPrimary"];

        foreach (var b in new[] { TrfStAllBtn, TrfStActiveBtn, TrfStErrorBtn, TrfStDoneBtn })
        {
            bool match = string.Equals(b.Tag?.ToString(), st, StringComparison.OrdinalIgnoreCase);
            b.Background = match ? activeBg : idleBg;
            b.Foreground = match ? Brushes.White : idleFg;
        }
        RefreshTransferMetricsAndGrid();
    }

    private void ShellTransferGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateTransferErrorBar(ShellTransferGrid.SelectedItem as TransferMonitorItemDto);
    }

    private void UpdateTransferErrorBar(TransferMonitorItemDto? item)
    {
        TrfCancelBtn.IsEnabled = item != null && item.CanCancel;
        TrfRetryBtn.IsEnabled = item != null && item.CanRetry;

        if (item == null || (!item.IsError && !item.IsCancelled && item.Status != "DEFERRED_ON_AIR"))
        {
            TrfSelectedErrorBar.Visibility = Visibility.Collapsed;
            return;
        }

        TrfSelectedErrorBar.Visibility = Visibility.Visible;
        TrfErrCodeText.Text = item.ErrorCode;
        TrfErrCodeBadge.Background = item.IsError
            ? new SolidColorBrush(Color.FromRgb(185, 28, 28))
            : new SolidColorBrush(Color.FromRgb(100, 116, 139));
        TrfSelectedErrorBar.BorderBrush = item.IsError
            ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
            : new SolidColorBrush(Color.FromRgb(100, 116, 139));
        TrfErrTitleText.Text = $"[{item.ChannelShortLabel}] {item.ErrorTitle} — {item.TargetFileName}";
        TrfErrHintText.Text = string.IsNullOrWhiteSpace(item.ActionHint) ? item.RawError : item.ActionHint;
    }

    private void TrfCopyDiagBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ShellTransferGrid.SelectedItem is not TransferMonitorItemDto item) return;
        try
        {
            Clipboard.SetText(item.DiagnosticCopyText);
            TrfFeedbackText.Text = "✓ Detay kopyalandı";
        }
        catch { }
    }

    private async void TrfRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        TrfFeedbackText.Text = "Yenileniyor...";
        await RefreshUnifiedTransfersAsync();
        TrfFeedbackText.Text = $"✓ Güncellendi ({DateTime.Now:HH:mm:ss})";
    }

    private async void TrfCancelSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        var orch = ActiveOrch;
        if (orch == null || ShellTransferGrid.SelectedItem is not TransferMonitorItemDto item) return;
        if (!item.CanCancel) return;

        if (MessageBox.Show($"[{item.ChannelShortLabel}] '{item.TargetFileName}' transferi iptal edilsin mi?",
                "Transfer İptal", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var (_, msg) = await orch.CancelTransferAsync(item.JobId);
        TrfFeedbackText.Text = msg;
        await RefreshUnifiedTransfersAsync();
    }

    private async void TrfRetrySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        var orch = ActiveOrch;
        if (orch == null || ShellTransferGrid.SelectedItem is not TransferMonitorItemDto item) return;
        if (!item.CanRetry) return;

        var (_, msg) = await orch.RetryTransferAsync(item.JobId);
        TrfFeedbackText.Text = msg;
        await RefreshUnifiedTransfersAsync();
    }

    private async void TrfCancelAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var orch = ActiveOrch;
        if (orch == null) return;
        var targets = _transferVisible.Where(i => i.IsActive || i.IsQueued).ToList();
        if (targets.Count == 0)
        {
            TrfFeedbackText.Text = "Durdurulacak aktif transfer yok.";
            return;
        }
        if (MessageBox.Show($"Görünümdeki {targets.Count} aktif/sıradaki transfer durdurulsun mu?",
                "Tümünü Durdur", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        int cancelled = 0;
        foreach (var j in targets)
        {
            var (ok, _) = await orch.CancelTransferAsync(j.JobId);
            if (ok) cancelled++;
        }
        TrfFeedbackText.Text = $"⛔ {cancelled}/{targets.Count} transfer iptal edildi.";
        await RefreshUnifiedTransfersAsync();
    }

    private async void TrfClearFinishedBtn_Click(object sender, RoutedEventArgs e)
    {
        var orch = ActiveOrch;
        if (orch == null) return;

        string scopeLabel = _trfChannelFilter == "ALL" ? "HD ve WAY" : _trfChannelFilter;
        if (MessageBox.Show($"{scopeLabel} kanallarına ait biten, iptal edilen ve hatalı transfer kayıtları temizlensin mi?\n\n(Devam eden aktarımlara dokunulmaz.)",
                "Transfer Alanını Temizle", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
            return;

        int totalDeleted = 0;
        var channels = new List<string>();
        if (_trfChannelFilter is "ALL" or "HD" && _hdDeck != null) channels.Add(_hdDeck.Settings.PlaylistChannelCode);
        if (_trfChannelFilter is "ALL" or "WAY" && _wayDeck != null) channels.Add(_wayDeck.Settings.PlaylistChannelCode);
        if (channels.Count == 0) channels.Add(PrimaryDeck.Settings.PlaylistChannelCode);

        foreach (var ch in channels.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (ok, del, _) = await orch.ClearFinishedTransfersAsync(ch, includeErrors: true);
            if (ok) totalDeleted += del;
        }

        TrfFeedbackText.Text = $"🧹 {totalDeleted} kayıt temizlendi.";
        await RefreshUnifiedTransfersAsync();
    }

    private static double ComputeJobElapsedSeconds(OrchestratorTransferJobDto j, DateTime nowUtc)
    {
        if (!DateTimeOffset.TryParse(j.StartedAt, out var start))
        {
            if (!DateTimeOffset.TryParse(j.CreatedAt, out start)) return 0;
        }
        DateTimeOffset end = nowUtc;
        if (j.Status == "COMPLETED" && DateTimeOffset.TryParse(j.CompletedAt, out var comp))
            end = comp;
        else if (j.Status is "DEAD_LETTER" or "FAILED_RETRY" && DateTimeOffset.TryParse(j.UpdatedAt, out var upd))
            end = upd;
        double diff = (end - start).TotalSeconds;
        return diff > 0 && diff < 86400 ? diff : 0;
    }

    // =========================================================================
    // 5. DEDICATED DISK MANAGEMENT & AUTOMATIC SAFE CLEANUP (HD + WAY)
    // =========================================================================

    private void LoadDiskAutoSettingsToUi()
    {
        _loadingDiskUi = true;
        try
        {
            if (_hdDeck != null)
            {
                DiskHdAutoCheck.IsChecked = _hdDeck.Settings.AutoDiskCleanupEnabled;
                SelectThresholdCombo(DiskHdThresholdCombo, _hdDeck.Settings.AutoDiskCleanupThresholdGb);
            }
            if (_wayDeck != null)
            {
                DiskWayAutoCheck.IsChecked = _wayDeck.Settings.AutoDiskCleanupEnabled;
                SelectThresholdCombo(DiskWayThresholdCombo, _wayDeck.Settings.AutoDiskCleanupThresholdGb);
            }
            UpdateDiskAutoBadges();
        }
        finally
        {
            _loadingDiskUi = false;
        }
    }

    private static void SelectThresholdCombo(ComboBox combo, int gb)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (item.Tag?.ToString() == gb.ToString())
            {
                combo.SelectedItem = item;
                return;
            }
        }
        combo.SelectedIndex = 1; // 500 GB default
    }

    private static int GetThresholdGb(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int v))
            return v;
        return 500;
    }

    private void DiskAutoSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingDiskUi || (_hdDeck == null && _wayDeck == null)) return;

        if (_hdDeck != null)
        {
            _hdDeck.Settings.AutoDiskCleanupEnabled = DiskHdAutoCheck.IsChecked == true;
            _hdDeck.Settings.AutoDiskCleanupThresholdGb = GetThresholdGb(DiskHdThresholdCombo);
            _hdDeck.Settings.Save();
        }

        if (_wayDeck != null)
        {
            _wayDeck.Settings.AutoDiskCleanupEnabled = DiskWayAutoCheck.IsChecked == true;
            _wayDeck.Settings.AutoDiskCleanupThresholdGb = GetThresholdGb(DiskWayThresholdCombo);
            _wayDeck.Settings.Save();
        }

        UpdateDiskAutoBadges();
    }

    private void UpdateDiskAutoBadges()
    {
        if (_hdDeck != null)
        {
            bool hdOn = _hdDeck.Settings.AutoDiskCleanupEnabled;
            DiskHdAutoBadge.Background = hdOn ? new SolidColorBrush(Color.FromRgb(21, 128, 61)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            DiskHdAutoBadgeText.Text = hdOn ? $"● OTO SİLME: AKTİF (<{_hdDeck.Settings.AutoDiskCleanupThresholdGb} GB)" : "○ OTO SİLME: PASİF";
            DiskHdAutoBadgeText.Foreground = hdOn ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225));
        }

        if (_wayDeck != null)
        {
            bool wayOn = _wayDeck.Settings.AutoDiskCleanupEnabled;
            DiskWayAutoBadge.Background = wayOn ? new SolidColorBrush(Color.FromRgb(21, 128, 61)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            DiskWayAutoBadgeText.Text = wayOn ? $"● OTO SİLME: AKTİF (<{_wayDeck.Settings.AutoDiskCleanupThresholdGb} GB)" : "○ OTO SİLME: PASİF";
            DiskWayAutoBadgeText.Foreground = wayOn ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225));
        }
    }

    private static string FormatGb(double gb) =>
        gb >= 1024.0 ? $"{gb / 1024.0:F2} TB" : $"{gb:F1} GB";

    private void UpdateDiskPanelMetrics()
    {
        if (_hdDeck != null)
            UpdateSingleDiskCard(_hdDeck, DiskHdPathText, DiskHdProgressBar, DiskHdUsedText, DiskHdPctText, DiskHdFreeText, DiskHdTotalText, DiskHdStatusText);
        if (_wayDeck != null)
            UpdateSingleDiskCard(_wayDeck, DiskWayPathText, DiskWayProgressBar, DiskWayUsedText, DiskWayPctText, DiskWayFreeText, DiskWayTotalText, DiskWayStatusText);
        UpdateDiskAutoBadges();
    }

    private static void UpdateSingleDiskCard(
        ChannelDeckControl deck,
        TextBlock pathText,
        ProgressBar bar,
        TextBlock usedText,
        TextBlock pctText,
        TextBlock freeText,
        TextBlock totalText,
        TextBlock statusText)
    {
        pathText.Text = $"{deck.Settings.EngineHost}:{deck.Settings.EnginePort} • {deck.ServerClipsDir}";
        if (!deck.IsEngineConnected || deck.DiskTotalGb <= 0)
        {
            bar.Value = 0;
            usedText.Text = "--";
            pctText.Text = deck.IsEngineConnected ? "Bekleniyor" : "Bağlı Değil";
            freeText.Text = "--";
            totalText.Text = "--";
        }
        else
        {
            double total = deck.DiskTotalGb;
            double free = Math.Clamp(deck.DiskFreeGb, 0, total);
            double used = Math.Max(0, total - free);
            double pct = Math.Clamp((used * 100.0) / total, 0, 100);

            bar.Value = pct;
            bar.Foreground = pct >= 88
                ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
                : (pct >= 72
                    ? new SolidColorBrush(Color.FromRgb(217, 119, 6))
                    : new SolidColorBrush(Color.FromRgb(34, 197, 94)));

            usedText.Text = FormatGb(used);
            pctText.Text = $"%{pct:F1} dolu";
            freeText.Text = FormatGb(free);
            totalText.Text = FormatGb(total);
        }

        if (!string.IsNullOrWhiteSpace(deck.Settings.LastDiskCleanupSummary))
            statusText.Text = $"Son temizlik: {deck.Settings.LastDiskCleanupSummary}";
    }

    private async void DiskAnalyzeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var deck = tag == "WAY" ? _wayDeck : _hdDeck;
        if (deck == null) return;
        var statusTxt = tag == "WAY" ? DiskWayStatusText : DiskHdStatusText;

        btn.IsEnabled = false;
        statusTxt.Text = "🔍 Kullanılmayan eski klipler analiz ediliyor...";
        try
        {
            var res = await deck.AnalyzeUnusedClipsAsync(deck.Settings.AutoDiskCleanupMinAgeHours);
            if (!res.Ok)
            {
                statusTxt.Text = $"⚠ Analiz hatası: {res.Error}";
                return;
            }
            statusTxt.Text = res.Candidates == 0
                ? $"✓ Temiz — Taranan: {res.Scanned}, Korunan: {res.Protected}, Silinecek eski klip yok."
                : $"📊 Analiz: {res.Candidates} eski klip temizlenebilir (~{res.CandidateGb:F2} GB yer açılır) • Korunan: {res.Protected}";
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async void DiskCleanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var deck = tag == "WAY" ? _wayDeck : _hdDeck;
        if (deck == null) return;
        var statusTxt = tag == "WAY" ? DiskWayStatusText : DiskHdStatusText;

        btn.IsEnabled = false;
        statusTxt.Text = "🔍 Önizleme hazırlanıyor...";
        try
        {
            var dry = await deck.AnalyzeUnusedClipsAsync(deck.Settings.AutoDiskCleanupMinAgeHours);
            if (!dry.Ok)
            {
                MessageBox.Show(dry.Error, "Disk Temizliği", MessageBoxButton.OK, MessageBoxImage.Warning);
                statusTxt.Text = $"⚠ {dry.Error}";
                return;
            }
            if (dry.Candidates == 0)
            {
                statusTxt.Text = $"✓ Disk temiz: silinecek kullanılmayan eski klip yok ({dry.Protected} korunan).";
                MessageBox.Show($"Silinecek kullanılmayan eski klip bulunamadı.\n\nKlasör: {deck.ServerClipsDir}\nTaranan: {dry.Scanned}\nKorunan: {dry.Protected}",
                    "Disk Temiz", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string samplePreview = dry.Samples.Count > 0
                ? "\n\nÖrnek dosyalar:\n• " + string.Join("\n• ", dry.Samples)
                : "";
            var ask = MessageBox.Show(
                $"{deck.Settings.ChannelName} ({deck.ServerClipsDir}) Güvenli Disk Temizliği:\n\n" +
                $"• Taranan klip: {dry.Scanned}\n" +
                $"• Korunan (yayında/listede/bugün-yarın/intro): {dry.Protected}\n" +
                $"• Son 24 saat (korunan): {dry.Recent}\n" +
                $"• SİLİNECEK: {dry.Candidates} dosya (~{dry.CandidateGb:F2} GB yer açılacak)" +
                samplePreview +
                "\n\nKalıcı olarak silinsin mi?",
                "Güvenli Disk Temizliği Onayı",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

            if (ask != MessageBoxResult.Yes)
            {
                statusTxt.Text = "İptal edildi.";
                return;
            }

            statusTxt.Text = $"🧹 {dry.Candidates} klip temizleniyor...";
            var exec = await deck.ExecuteUnusedClipsCleanupAsync(deck.Settings.AutoDiskCleanupMinAgeHours);
            statusTxt.Text = exec.Ok ? $"✓ {exec.Message}" : $"⚠ {exec.Message}";
            UpdateDiskPanelMetrics();
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async Task CheckAutoDiskCleanupAsync()
    {
        if (_autoDiskBusy) return;
        _autoDiskBusy = true;
        try
        {
            foreach (var deck in new[] { _hdDeck, _wayDeck })
            {
                if (deck == null) continue;
                if (!deck.Settings.AutoDiskCleanupEnabled) continue;
                if (!deck.IsEngineConnected || deck.DiskFreeGb <= 0) continue;
                if (deck.DiskFreeGb >= deck.Settings.AutoDiskCleanupThresholdGb) continue;

                var dry = await deck.AnalyzeUnusedClipsAsync(deck.Settings.AutoDiskCleanupMinAgeHours);
                if (dry.Ok && dry.Candidates > 0)
                {
                    await deck.ExecuteUnusedClipsCleanupAsync(deck.Settings.AutoDiskCleanupMinAgeHours);
                }
            }
            if (_activeDrawer == "DISK")
                UpdateDiskPanelMetrics();
        }
        catch { }
        finally
        {
            _autoDiskBusy = false;
        }
    }
}
