using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private readonly ArchiveSearchService _archiveSearch = new();
    private readonly ObservableCollection<ArchiveMediaItemDto> _archiveResults = new();
    private readonly ObservableCollection<LogoFileDto> _filteredBannerFiles = new();
    private readonly ObservableCollection<MamMediaItemDto> _mamBannerResults = new();
    private readonly ObservableCollection<ScheduledBannerDto> _scheduledBanners = new();
    private readonly ObservableCollection<ClockPresetDto> _clockPresets = new();
    private readonly ObservableCollection<ImsakiyePresetDto> _imsakiyePresets = new();
    private readonly ObservableCollection<TransferMonitorItemDto> _transferMonitorItems = new();
    private readonly ObservableCollection<TransferLogRowDto> _transferLogRows = new();
    private List<TransferMonitorItemDto> _transferMonitorAllItems = new();
    private string _transferFilterMode = "ALL";
    private long _currentMainActiveJobId;
    private DispatcherTimer? _transferPollTimer;
    private DispatcherTimer? _transferAnimTimer;
    private bool _transferMonitorBusy;
    private bool _transferLogsBusy;
    private int _transferAnimPhase;
    private readonly Dictionary<long, string> _loggedTransferStates = new();
    private bool _transferInitialSeedDone;
    private bool _mainTransferErrorDismissed;
    private long _lastMainTransferErrJobId;

    private DispatcherTimer? _searchDebounceTimer;
    private CancellationTokenSource? _searchCts;
    private DispatcherTimer? _bannerSearchDebounceTimer;
    private CancellationTokenSource? _bannerSearchCts;
    private string _bannerSourceMode = "LOCAL";

    // On-Demand Zero-Impact Live Program Monitor
    private bool _programMonitorOpen;
    private bool _programMonitorBusy;
    private ulong _lastMonitorSeq;
    private DispatcherTimer? _programMonitorTimer;

    // External / Fullscreen Clip Player window state
    private Window? _fullscreenPlayerWin;
    private bool _isClipPlayerFullscreen;
    private CancellationTokenSource? _propsLookupCts;
    private CancellationTokenSource? _playerLoadCts;
    private string _lastPropResolvedPreviewPath = "";
    private string _lastPropResolvedSourceLabel = "";
    private string _lastPropItemId = "";

    private void InitializeExtendedPanels()
    {
        ArchiveSearchGrid.ItemsSource = _archiveResults;
        CgBannerListBox.ItemsSource = _filteredBannerFiles;
        MamBannerSearchGrid.ItemsSource = _mamBannerResults;
        ScheduledBannersGrid.ItemsSource = _scheduledBanners;
        ClockPresetsListBox.ItemsSource = _clockPresets;
        ImsakiyePresetsListBox.ItemsSource = _imsakiyePresets;
        TransferQueueGrid.ItemsSource = _transferMonitorItems;
        TransferLogsGrid.ItemsSource = _transferLogRows;
        TransferErrorGuideBox.Text = TransferErrorCatalog.ReferenceGuideText;
        InitializeTransferMonitor();

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _searchDebounceTimer.Tick += async (_, _) =>
        {
            _searchDebounceTimer.Stop();
            await ExecuteSearchAsync();
        };

        _bannerSearchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _bannerSearchDebounceTimer.Tick += async (_, _) =>
        {
            _bannerSearchDebounceTimer.Stop();
            await ExecuteBannerSearchAsync();
        };

        // Program Monitor runs at ~5 fps ONLY when user clicks "Yayın Ekranını Aç" (0% overhead when closed!)
        _programMonitorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _programMonitorTimer.Tick += ProgramMonitorTimer_Tick;

        ClipPlayerCtrl.SaveTrimRequested += ClipPlayerCtrl_SaveTrimRequested;
        ClipPlayerCtrl.PopOutRequested += () => FloatToolWindowByKey("CLIPPLAYER");
        ClipPlayerCtrl.FullscreenRequested += ToggleClipPlayerFullscreen;

        RefreshClockPresetsUi();
        RefreshImsakiyePresetsUi();
    }

    private void ShutdownExtendedPanels()
    {
        StopProgramMonitor();
        _transferPollTimer?.Stop();
        _transferAnimTimer?.Stop();
        _searchDebounceTimer?.Stop();
        _bannerSearchDebounceTimer?.Stop();
        try { _searchCts?.Cancel(); } catch { }
        try { _bannerSearchCts?.Cancel(); } catch { }
        try { _playerLoadCts?.Cancel(); } catch { }
        if (_fullscreenPlayerWin != null)
        {
            try { _fullscreenPlayerWin.Close(); } catch { }
        }
        ClipPlayerCtrl.DisposePlayer();
    }

    // =========================================================================
    // 1. ON-DEMAND LIVE PROGRAM MONITOR (ZERO IMPACT ON SDI 1)
    // =========================================================================

    private void HeroMonitorStandby_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_programMonitorOpen) ToggleProgramMonitorBtn_Click(sender, new RoutedEventArgs());
    }

    private void ToggleProgramMonitorBtn_Click(object sender, RoutedEventArgs e)
    {
        _programMonitorOpen = !_programMonitorOpen;
        if (_programMonitorOpen)
        {
            ProgramMonitorBody.Visibility = Visibility.Visible;
            HeadphoneBtn.Visibility = Visibility.Visible;
            ToggleProgramMonitorBtn.Content = IsEnglish ? "⏹ Close Screen" : "⏹ Ekranı Kapat";
            ToggleProgramMonitorBtn.Background = new SolidColorBrush(Color.FromRgb(153, 27, 27));
            ToggleProgramMonitorBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            MonitorLiveDot.Background = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            MonitorStatusNote.Text = IsEnglish
                ? "⚡ Isolated low-bandwidth preview — zero impact on SDI 1."
                : "⚡ Ayrı thread üzerinden düşük bant ön izleme — SDI 1 çıkışını etkilemez.";
            _lastMonitorSeq = 0;
            _programMonitorTimer?.Start();
        }
        else
        {
            StopProgramMonitor();
        }
    }

    private void StopProgramMonitor()
    {
        _programMonitorOpen = false;
        _programMonitorTimer?.Stop();
        ProgramMonitorBody.Visibility = Visibility.Collapsed;
        HeadphoneBtn.Visibility = Visibility.Collapsed;
        if (_headphoneActive)
        {
            _headphoneActive = false;
            _audioMonitor.Stop();
            HeadphoneBtn.Content = "🔇";
            HeadphoneBtn.Background = (Brush)Application.Current.Resources["BtnBg"];
            HeadphoneBtn.Foreground = (Brush)Application.Current.Resources["TextPrimary"];
        }
        ToggleProgramMonitorBtn.Content = IsEnglish ? "📺 Live Screen" : "📺 Canlı Ekran";
        ToggleProgramMonitorBtn.Background = new SolidColorBrush(Color.FromRgb(29, 78, 216));
        ToggleProgramMonitorBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        MonitorLiveDot.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        LiveProgramMonitorImage.Source = null;
    }

    private async void ProgramMonitorTimer_Tick(object? sender, EventArgs e)
    {
        if (!_programMonitorOpen || _programMonitorBusy || !_rpc.IsConnected) return;
        _programMonitorBusy = true;
        try
        {
            using var cts = new CancellationTokenSource(1500);
            var resp = await _rpc.CallAsync("preview.get_frame", null, cts.Token);
            if (!_programMonitorOpen || !resp.Ok) return;

            ulong seq = resp.Result.TryGetProperty("seq", out var sEl) ? sEl.GetUInt64() : 0;
            if (seq > 0 && seq == _lastMonitorSeq) return;

            if (resp.Result.TryGetProperty("program_jpeg", out var b64El) ||
                resp.Result.TryGetProperty("program_jpeg_b64", out b64El))
            {
                string? b64 = b64El.GetString();
                if (!string.IsNullOrEmpty(b64))
                {
                    var bmp = await Task.Run(() => DecodeFrozenJpeg(b64));
                    if (bmp != null && _programMonitorOpen)
                    {
                        LiveProgramMonitorImage.Source = bmp;
                        _lastMonitorSeq = seq;
                    }
                }
            }
        }
        catch { }
        finally
        {
            _programMonitorBusy = false;
        }
    }

    private static BitmapImage? DecodeFrozenJpeg(string base64)
    {
        try
        {
            byte[] bytes = Convert.FromBase64String(base64);
            using var ms = new MemoryStream(bytes);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateProgramMonitorTelemetry(EngineStatusDto st)
    {
        if (!_programMonitorOpen) return;
        MonitorActiveClipText.Text = string.IsNullOrEmpty(st.ActiveItemTitle) ? st.ActiveSource : st.ActiveItemTitle;
        MonitorTcText.Text = $"PGM TC: {st.ProgramTc}   |   {st.TransportState}";
        MonitorOverlayBadge.Text = st.EmergencySlate
            ? "ACİL SLATE"
            : (st.LiveOverride || st.ActiveSource == "LIVE_SDI" ? "● CANLI SDI" : $"PGM • SDI {_settings.SdiOutputChannel}");

        if (st.ProgramVuDbfs is { Length: >= 2 })
        {
            MonitorVuLeftBar.Value = Math.Clamp(st.ProgramVuDbfs[0], -60.0, 0.0);
            MonitorVuRightBar.Value = Math.Clamp(st.ProgramVuDbfs[1], -60.0, 0.0);
        }
    }

    // =========================================================================
    // 2. RESIZABLE PANEL GRIDS (LİSTE & ARAMA)
    // =========================================================================

    private void DailyGridResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double next = Math.Clamp(DailyGridRowDef.Height.Value + e.VerticalChange, 160, 900);
        DailyGridRowDef.Height = new GridLength(next);
    }

    private void TransferGridResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double cur = double.IsNaN(TransferQueueGrid.Height) ? 185 : TransferQueueGrid.Height;
        TransferQueueGrid.Height = Math.Clamp(cur + e.VerticalChange, 110, 720);
    }

    private void SearchGridResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double next = Math.Clamp(SearchGridRowDef.Height.Value + e.VerticalChange, 220, 900);
        SearchGridRowDef.Height = new GridLength(next);
    }

    // =========================================================================
    // 3. LIVE DEBOUNCED MULTI-SOURCE SEARCH (MAM + YAYIN ARŞİVİ 6.70 + DİSK)
    // =========================================================================

    private void SearchQueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsToolWindowOpen("SEARCH")) return;
        if (_searchDebounceTimer == null) return;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private async void RefreshArchiveIndexBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunArchiveSearchAsync(forceReindex: true);
    }

    private async Task RunArchiveSearchAsync(bool forceReindex)
    {
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        string root = string.IsNullOrWhiteSpace(_settings.ArchiveShareRoot)
            ? @"\\172.30.6.70\tv_yayin_arsiv"
            : _settings.ArchiveShareRoot;

        if (forceReindex || _archiveSearch.CachedCount == 0)
        {
            SearchStatusText.Text = $"Yayın arşivi taranıyor ({root})...";
            var (ok, msg, _) = await _archiveSearch.EnsureIndexedAsync(
                root, _settings.SmbUsername, _settings.GetSmbPassword(), forceReindex, ct);
            if (ct.IsCancellationRequested) return;
            if (!ok)
            {
                SearchStatusText.Text = msg;
                return;
            }
        }

        string q = SearchQueryBox.Text.Trim();
        var matches = _archiveSearch.SearchCached(q);
        _archiveResults.Clear();
        foreach (var item in matches) _archiveResults.Add(item);

        SearchStatusText.Text = string.IsNullOrEmpty(q)
            ? $"Yayın Arşivi (6.70): {matches.Count:N0} dosya hazır"
            : $"Yayın Arşivi (6.70): {matches.Count:N0} eşleşme";
    }

    private async void SearchPreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_searchSource == "MAM" && MamSearchGrid.SelectedItem is MamMediaItemDto m)
        {
            await OpenToolWindowAsync("CLIPPLAYER", autoLoadSelection: false);
            ClipPlayerCtrl.ShowLoadingState(m.Name, "172.30.6.70 Yayın Arşivi / TV MAM yolu aranıyor...");
            var (path, label) = await ResolvePreviewFromArchiveOrMamAsync(m.FileName, m.Name, m.FileId, m.HighResPath);
            ClipPlayerCtrl.LoadClip(m.Name, path, "", 0, -1, m.DurationFrames, autoPlay: true, sourceLabel: label);
        }
        else if (_searchSource == "ARCHIVE" && ArchiveSearchGrid.SelectedItem is ArchiveMediaItemDto a)
        {
            await LoadExternalClipIntoPlayerAsync(Path.GetFileNameWithoutExtension(a.FileName), a.FullPath, "", 0, -1, 0, autoPlay: true, sourceLabel: "📂 Yayın Arşivi (172.30.6.70)");
        }
        else if (_searchSource == "LOCAL" && LocalClipsGrid.SelectedItem is ClipMetadataDto c)
        {
            await OpenToolWindowAsync("CLIPPLAYER", autoLoadSelection: false);
            ClipPlayerCtrl.ShowLoadingState(Path.GetFileNameWithoutExtension(c.FileName), "172.30.6.70 Yayın Arşivi / TV MAM yolu aranıyor (206'ya yüklenmeden)...");
            var (path, label) = await ResolvePreviewFromArchiveOrMamAsync(c.FileName, Path.GetFileNameWithoutExtension(c.FileName), null, null);
            ClipPlayerCtrl.LoadClip(Path.GetFileNameWithoutExtension(c.FileName), path, "", 0, -1, c.DurationFrames, autoPlay: true, sourceLabel: label);
        }
        else
        {
            SearchStatusText.Text = "Ön izlemek için listeden bir klip seçin.";
        }
    }

    private async void ArchiveSearchGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        await AddSelectedSearchItemsAsync(insertAfterSelected: true);
    }

    private void SearchGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchSelectedFullNameText == null) return;
        if (_searchSource == "MAM" && MamSearchGrid.SelectedItem is MamMediaItemDto m)
        {
            SearchSelectedFullNameText.Text = $"#{m.FileId}  •  {m.FileName}  •  {m.DurationDotTc}  •  {m.ServerStatus}";
            SearchSelectedFullNameText.ToolTip = $"{m.Name}\nDosya: {m.FileName}\nKategori: {m.CategoryName}\nYol: {m.HighResPath}";
        }
        else if (_searchSource == "ARCHIVE" && ArchiveSearchGrid.SelectedItem is ArchiveMediaItemDto a)
        {
            SearchSelectedFullNameText.Text = $"📂 {a.FileName}  •  {a.RelativeFolder}  •  {a.SizeMb}";
            SearchSelectedFullNameText.ToolTip = a.FullPath;
        }
        else if (_searchSource == "LOCAL" && LocalClipsGrid.SelectedItem is ClipMetadataDto c)
        {
            SearchSelectedFullNameText.Text = $"💿 {c.FileName}  •  {c.DurationTc}  •  {c.SizeMb}";
            SearchSelectedFullNameText.ToolTip = c.FilePath;
        }
        else
        {
            SearchSelectedFullNameText.Text = "Çift tıklayınca veya 'Altına Ekle' ile seçili satırın hemen altına eklenir.";
            SearchSelectedFullNameText.ToolTip = null;
        }
    }

    // =========================================================================
    // 4. LOGO LISTBOX + BANNER SEARCH & MAM BANNER SEARCH
    // =========================================================================

    private async void CgLogoListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_cgUpdatingUi || !_rpc.IsConnected || CgLogoListBox.SelectedItem is not LogoFileDto item) return;
        await SendLogoUpdateAsync(item.FileName, null);
    }

    private async void CgLogoListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_rpc.IsConnected || CgLogoListBox.SelectedItem is not LogoFileDto item) return;
        await SendLogoUpdateAsync(item.FileName, true);
    }

    private async void BannerSourceTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        _bannerSourceMode = mode;
        UpdateBannerTabColors();

        bool isLocal = mode == "LOCAL";
        CgBannerListBox.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
        MamBannerSearchGrid.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;

        await ExecuteBannerSearchAsync();
    }

    private void UpdateBannerTabColors()
    {
        bool isLocal = _bannerSourceMode == "LOCAL";
        var res = Application.Current.Resources;
        var activeBg = new SolidColorBrush(Color.FromRgb(106, 27, 154));
        var idleBg = (Brush)res["BtnBg"];
        var idleFg = (Brush)res["TextPrimary"];

        BannerTabLocalBtn.Background = isLocal ? activeBg : idleBg;
        BannerTabLocalBtn.Foreground = isLocal ? Brushes.White : idleFg;
        BannerTabMamBtn.Background = !isLocal ? activeBg : idleBg;
        BannerTabMamBtn.Foreground = !isLocal ? Brushes.White : idleFg;
    }

    private void BannerSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_bannerSourceMode == "LOCAL")
        {
            ApplyBannerLocalFilter();
            return;
        }
        if (_bannerSearchDebounceTimer == null) return;
        _bannerSearchDebounceTimer.Stop();
        _bannerSearchDebounceTimer.Start();
    }

    private void ApplyBannerLocalFilter()
    {
        string q = ArchiveSearchService.NormalizeTurkish(BannerSearchBox.Text.Trim());
        var prevSelected = CgBannerListBox.SelectedItem as LogoFileDto;
        _filteredBannerFiles.Clear();
        foreach (var b in _bannerFiles)
        {
            if (string.IsNullOrEmpty(q) || ArchiveSearchService.NormalizeTurkish(b.FileName).Contains(q, StringComparison.Ordinal))
                _filteredBannerFiles.Add(b);
        }
        if (prevSelected != null && _filteredBannerFiles.Contains(prevSelected))
            CgBannerListBox.SelectedItem = prevSelected;
        else if (_filteredBannerFiles.Count > 0 && CgBannerListBox.SelectedItem == null)
            CgBannerListBox.SelectedIndex = 0;
    }

    private async Task ExecuteBannerSearchAsync()
    {
        if (_bannerSourceMode == "LOCAL")
        {
            ApplyBannerLocalFilter();
            return;
        }

        _bannerSearchCts?.Cancel();
        _bannerSearchCts = new CancellationTokenSource();
        var ct = _bannerSearchCts.Token;

        string q = BannerSearchBox.Text.Trim();
        _mamBannerResults.Clear();
        if (string.IsNullOrWhiteSpace(q)) return;

        try
        {
            var list = await _mam.SearchMediaAsync(q, 0, false, requireQuery: true, ct: ct);
            if (ct.IsCancellationRequested) return;
            foreach (var item in list) _mamBannerResults.Add(item);
        }
        catch { }
    }

    // =========================================================================
    // 5. BROADCAST CLIP PLAYER & FRAME-ACCURATE TRIM (IN / OUT) + FULLSCREEN
    // =========================================================================

    private async void OpenPlayerFromPropsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistItemDto it) return;
        await LoadPlaylistItemIntoPlayerAsync(it, autoPlay: true);
    }

    private async Task LoadPlaylistItemIntoPlayerAsync(PlaylistItemDto it, bool autoPlay)
    {
        if (it.Type == "LIVE")
        {
            _playerLoadCts?.Cancel();
            await OpenToolWindowAsync("CLIPPLAYER", autoLoadSelection: false);
            ClipPlayerCtrl.LoadClip(it.NameText, "", it.Id, 0, -1, 0, false);
            ClipPlayerCtrl.SetFeedback("CANLI SDI girişi dosya oynatıcıda ön izlenemez.", isError: true);
            return;
        }

        // If this exact item is already loaded in the player and user didn't explicitly request autoPlay,
        // keep current playback / trim position untouched!
        if (!autoPlay && ClipPlayerCtrl.CurrentPlaylistItemId == it.Id && ClipPlayerCtrl.HasLoadedMedia)
            return;

        _playerLoadCts?.Cancel();
        _playerLoadCts = new CancellationTokenSource();
        var ct = _playerLoadCts.Token;

        await OpenToolWindowAsync("CLIPPLAYER", autoLoadSelection: false);

        // Reuse cached preview path if Properties already resolved this exact item
        if (_lastPropItemId == it.Id && !string.IsNullOrEmpty(_lastPropResolvedPreviewPath) && File.Exists(_lastPropResolvedPreviewPath))
        {
            ClipPlayerCtrl.LoadClip(it.NameText, _lastPropResolvedPreviewPath, it.Id, it.InFrame, it.OutFrame, it.DurationFrames, autoPlay, _lastPropResolvedSourceLabel);
            return;
        }

        ClipPlayerCtrl.ShowLoadingState(it.NameText, "Manifest/CSV & 172.30.6.70 Yayın Arşivi / TV MAM yolu kontrol ediliyor...");
        string fn = Path.GetFileName(it.FilePath);
        var syncRow = FindManifestMetadataForItem(it);

        try
        {
            var (path, label) = await ResolvePreviewFromArchiveOrMamAsync(
                fn, it.NameText, syncRow?.MamFileId, syncRow?.SmbHighResPath,
                manifestRow: syncRow, ct: ct);
            if (ct.IsCancellationRequested) return;
            ClipPlayerCtrl.LoadClip(it.NameText, path, it.Id, it.InFrame, it.OutFrame, it.DurationFrames, autoPlay, label);
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadExternalClipIntoPlayerAsync(string title, string playablePath, string playlistItemId, long inF, long outF, long durF, bool autoPlay, string? sourceLabel = null)
    {
        await OpenToolWindowAsync("CLIPPLAYER", autoLoadSelection: false);
        ClipPlayerCtrl.LoadClip(title, playablePath, playlistItemId, inF, outF, durF, autoPlay, sourceLabel);
    }

    /// <summary>
    /// Resolves a clip strictly from 172.30.6.70 (Yayın Arşivi or TV MAM) or 192.168.3.70 TV MAM fallback.
    /// Uses manifest.json / klipler.csv paths FIRST (zero SQL roundtrip when ExistsOnSmb is valid!),
    /// then checks MAM DB FileLocations only when needed. NEVER touches 192.168.3.206!
    /// </summary>
    private async Task<(string Path, string SourceLabel)> ResolvePreviewFromArchiveOrMamAsync(
        string? fileName,
        string? clipTitle,
        int? knownMamFileId,
        string? hintUncPath,
        MamClipDetailsDto? prefetchedDetails = null,
        DailySyncRow? manifestRow = null,
        CancellationToken ct = default)
    {
        string fn = Path.GetFileName((fileName ?? "").Trim());
        if (string.IsNullOrEmpty(fn) && !string.IsNullOrWhiteSpace(clipTitle))
            fn = clipTitle.Trim().EndsWith(".mxf", StringComparison.OrdinalIgnoreCase) ? clipTitle.Trim() : clipTitle.Trim() + ".mxf";

        // 0. FAST PATH: If manifest.json / klipler.csv already gave us a valid 172.30.6.70 Yayın Arşivi path, verify directly (0 SQL calls!)
        string manifestSmb = LiberoMamService.RewriteToControllerNas(manifestRow?.SmbHighResPath ?? hintUncPath ?? "");
        if (!string.IsNullOrWhiteSpace(manifestSmb) &&
            !manifestSmb.Contains("192.168.3.206", StringComparison.OrdinalIgnoreCase) &&
            !manifestSmb.Contains("ClipsSemTV", StringComparison.OrdinalIgnoreCase))
        {
            bool existsFast = await Task.Run(() =>
            {
                if (File.Exists(manifestSmb)) return true;
                string? root = ExtractShareRoot(manifestSmb);
                if (!string.IsNullOrEmpty(root))
                    NetworkShareHelper.EnsureShareConnected(root, _settings.SmbUsername, _settings.GetSmbPassword());
                return File.Exists(manifestSmb);
            }, ct);
            if (existsFast)
                return (manifestSmb, LiberoMamService.ClassifyStoragePath(manifestSmb, 0));
        }

        var candidates = new List<(string Path, string Label)>();
        void AddCandidate(string? raw, string label)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string p = LiberoMamService.RewriteToControllerNas(raw);
            if (p.Contains("192.168.3.206", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("ClipsSemTV", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith(@"D:\Clips", StringComparison.OrdinalIgnoreCase))
                return;
            if (!candidates.Any(x => x.Path.Equals(p, StringComparison.OrdinalIgnoreCase)))
                candidates.Add((p, label));
        }

        if (!string.IsNullOrWhiteSpace(manifestSmb))
            AddCandidate(manifestSmb, LiberoMamService.ClassifyStoragePath(manifestSmb, 0));

        // 1. Lookup exact subfolder path in Libero MAM SQL DB (instant primary-key lookup when MamFileId came from manifest/csv!)
        int? fid = knownMamFileId ?? manifestRow?.MamFileId;
        var details = prefetchedDetails ?? await _mam.LookupClipDetailsAsync(string.IsNullOrEmpty(fn) ? (clipTitle ?? "") : fn, fid, ct);
        if (details != null)
        {
            foreach (var loc in details.Locations)
            {
                AddCandidate(loc.NormalizedPath, loc.LocationLabel);
                if (!string.Equals(loc.RawPath, loc.NormalizedPath, StringComparison.OrdinalIgnoreCase) &&
                    loc.RawPath.Contains("192.168.3.70", StringComparison.OrdinalIgnoreCase))
                {
                    AddCandidate(loc.RawPath, "🗄 TV MAM (3.70)");
                }
            }
        }

        // 2. Direct TV MAM HighRes probe (using physicalFileName from manifest/csv if different from lplFileId!)
        string mamRoot = string.IsNullOrWhiteSpace(_settings.MamShareRoot) ? @"\\172.30.6.70\tv_mam" : _settings.MamShareRoot.TrimEnd('\\');
        string physFn = manifestRow?.PhysicalFileName ?? "";
        foreach (string candidateName in new[] { physFn, fn }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddCandidate(Path.Combine(mamRoot, "HighRes", candidateName), "🗄 TV MAM (172.30.6.70)");
            AddCandidate(Path.Combine(mamRoot, candidateName), "🗄 TV MAM (172.30.6.70)");
        }

        // 3. Cached Archive search on 172.30.6.70\tv_yayin_arsiv
        if (!string.IsNullOrEmpty(fn))
        {
            var archHit = _archiveSearch.SearchCached(Path.GetFileNameWithoutExtension(fn))
                .FirstOrDefault(a => a.FileName.Equals(fn, StringComparison.OrdinalIgnoreCase));
            if (archHit != null)
                AddCandidate(archHit.FullPath, "📂 Yayın Arşivi (172.30.6.70)");
        }

        // 4. LowRes proxy fallback from manifest/csv if HighRes is not directly reachable
        if (!string.IsNullOrWhiteSpace(manifestRow?.LowResServerPath))
        {
            AddCandidate(manifestRow.LowResServerPath, "🎞 TV MAM Proxy (LowRes 172.30.6.70)");
        }

        // Verify candidates off UI thread, ensuring SMB share credentials are authenticated
        return await Task.Run(() =>
        {
            var authedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, label) in candidates)
            {
                if (ct.IsCancellationRequested) break;
                if (File.Exists(path)) return (path, label);

                string? shareRoot = ExtractShareRoot(path);
                if (!string.IsNullOrEmpty(shareRoot) && authedRoots.Add(shareRoot))
                {
                    NetworkShareHelper.EnsureShareConnected(shareRoot, _settings.SmbUsername, _settings.GetSmbPassword());
                    if (File.Exists(path)) return (path, label);
                }
            }
            return candidates.Count > 0 ? candidates[0] : ("", "Arşiv / TV MAM'da bulunamadı");
        }, ct);
    }

    private static string? ExtractShareRoot(string uncPath)
    {
        if (!uncPath.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = uncPath.Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }

    private async void ClipPlayerCtrl_SaveTrimRequested(string itemId, long inFrame, long outFrame)
    {
        if (!_rpc.IsConnected || string.IsNullOrEmpty(itemId))
        {
            ClipPlayerCtrl.SetFeedback("Yayın motoruna bağlı değil.", isError: true);
            return;
        }

        var resp = await _rpc.CallAsync("playlist.update_item", new
        {
            item_id = itemId,
            in_frame = inFrame,
            out_frame = outFrame
        });

        if (resp.Ok)
        {
            await RefreshPlaylistAsync();
            if (IsToolWindowOpen("PROPERTIES")) PopulateSelectedItemProperties();
            string outStr = outFrame > 0 ? Controls.ClipPlayerPanel.FramesToDotTc(outFrame) : "SON";
            ClipPlayerCtrl.SetFeedback($"✓ Trim kaydedildi ve motora gönderildi (In: {Controls.ClipPlayerPanel.FramesToDotTc(inFrame)} | Out: {outStr})");
            _ctrlLog.Info("Operator", $"Trim güncellendi (Item {itemId}): In={inFrame}, Out={outFrame}");
        }
        else
        {
            ClipPlayerCtrl.SetFeedback($"Hata: {resp.Error}", isError: true);
        }
    }

    private void FloatToolWindowByKey(string key)
    {
        var fakeBtn = new Button { Tag = key };
        FloatToolWindowBtn_Click(fakeBtn, new RoutedEventArgs());
        if (key == "CLIPPLAYER")
        {
            ClipPlayerCtrl.IsPoppedOut = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ClipPlayerCtrl.RebindVideoSurface());
        }
    }

    private void ToggleClipPlayerFullscreen()
    {
        if (_isClipPlayerFullscreen && _fullscreenPlayerWin != null)
        {
            _fullscreenPlayerWin.Close();
            return;
        }

        // Detach from wherever ClipPlayerCtrl currently lives (floating window or right dock)
        bool wasFloating = _floatingWindows.TryGetValue("CLIPPLAYER", out var prevFloatWin);
        if (wasFloating && prevFloatWin != null)
        {
            if (prevFloatWin.Content is Border b) b.Child = null;
        }
        else
        {
            HostClipPlayer.Content = null;
        }

        var res = Application.Current.Resources;
        var fsWin = new Window
        {
            Title = "🎬 Tam Ekran Klip Oynatıcı (ESC ile çık)",
            WindowStyle = WindowStyle.None,
            WindowState = WindowState.Maximized,
            Topmost = true,
            Background = (Brush)res["BgCard"],
            Foreground = (Brush)res["TextPrimary"],
            Content = BodyClipPlayer
        };

        fsWin.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Escape)
            {
                fsWin.Close();
                ke.Handled = true;
            }
        };

        fsWin.Closed += (_, _) =>
        {
            fsWin.Content = null;
            _isClipPlayerFullscreen = false;
            _fullscreenPlayerWin = null;

            if (wasFloating && prevFloatWin != null && _floatingWindows.ContainsKey("CLIPPLAYER"))
            {
                if (prevFloatWin.Content is Border b) b.Child = BodyClipPlayer;
                ClipPlayerCtrl.IsPoppedOut = true;
            }
            else
            {
                HostClipPlayer.Content = BodyClipPlayer;
                ClipPlayerCtrl.IsPoppedOut = false;
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ClipPlayerCtrl.RebindVideoSurface());
        };

        _fullscreenPlayerWin = fsWin;
        _isClipPlayerFullscreen = true;
        ClipPlayerCtrl.IsPoppedOut = true;
        fsWin.Show();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ClipPlayerCtrl.RebindVideoSurface());
    }

    // =========================================================================
    // 6. SUBTITLE LIVE CHARACTER COUNTER
    // =========================================================================

    private void CgSubtitleTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        int len = CgSubtitleTextBox.Text?.Length ?? 0;
        CgSubtitleCharCountText.Text = $"{len:N0} karakter • Zincir akış + bitişte yumuşak kapanış";
    }

    // =========================================================================
    // 7. CLOCK PRESETS (SAVE / SELECT / DELETE)
    // =========================================================================

    private void RefreshClockPresetsUi()
    {
        _clockPresets.Clear();
        foreach (var p in _settings.ClockPresets) _clockPresets.Add(p);
    }

    private void SaveClockPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        string name = ClockPresetNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = $"Saat ({CgClockXBox.Text.Trim()},{CgClockYBox.Text.Trim()})";

        int.TryParse(CgClockXBox.Text.Trim(), out int x);
        int.TryParse(CgClockYBox.Text.Trim(), out int y);
        if (!int.TryParse(CgClockSizeBox.Text.Trim(), out int sz)) sz = 38;
        string fmt = (CgClockFormatCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "HH:mm:ss";

        var existing = _settings.ClockPresets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var preset = existing ?? new ClockPresetDto { Name = name };
        preset.X = x;
        preset.Y = y;
        preset.FontFamily = string.IsNullOrWhiteSpace(CgClockFontCombo.Text) ? "Segoe UI" : CgClockFontCombo.Text.Trim();
        preset.FontSize = sz;
        preset.Format = fmt;
        preset.TextColor = string.IsNullOrWhiteSpace(CgClockColorBox.Text) ? "#FFFFFF" : CgClockColorBox.Text.Trim();
        preset.Bold = CgClockBoldCheck.IsChecked == true;
        preset.BoxEnabled = CgClockBoxCheck.IsChecked == true;
        preset.ShadowEnabled = CgClockShadowCheck.IsChecked == true;

        if (existing == null) _settings.ClockPresets.Add(preset);
        _settings.Save();
        ClockPresetNameBox.Text = "";
        RefreshClockPresetsUi();
        ClockPresetsListBox.SelectedItem = preset;
    }

    private void ClockPresetsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClockPresetsListBox.SelectedItem is not ClockPresetDto p) return;
        CgClockXBox.Text = p.X.ToString();
        CgClockYBox.Text = p.Y.ToString();
        CgClockFontCombo.Text = p.FontFamily;
        CgClockSizeBox.Text = p.FontSize.ToString();
        SelectComboByTag(CgClockFormatCombo, p.Format);
        CgClockColorBox.Text = p.TextColor;
        CgClockBoldCheck.IsChecked = p.Bold;
        CgClockBoxCheck.IsChecked = p.BoxEnabled;
        CgClockShadowCheck.IsChecked = p.ShadowEnabled;
    }

    private async void ApplySelectedClockPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ClockPresetsListBox.SelectedItem is not ClockPresetDto) return;
        if (_rpc.IsConnected) await SendClockUpdateAsync(null);
    }

    private void DeleteClockPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ClockPresetsListBox.SelectedItem is not ClockPresetDto p) return;
        _settings.ClockPresets.Remove(p);
        _settings.Save();
        RefreshClockPresetsUi();
    }

    // =========================================================================
    // 8. İMSAKİYE POSITION PRESETS & SAVED TEMPLATES
    // =========================================================================

    private async void HtmlPositionPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string coords) return;
        var parts = coords.Split(',');
        if (parts.Length == 2)
        {
            CgHtmlOffsetXBox.Text = parts[0];
            CgHtmlOffsetYBox.Text = parts[1];
            if (_rpc.IsConnected) await SendHtmlUpdateAsync(null, false);
        }
    }

    private void RefreshImsakiyePresetsUi()
    {
        _imsakiyePresets.Clear();
        foreach (var p in _settings.ImsakiyePresets) _imsakiyePresets.Add(p);
    }

    private void SaveImsakiyePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        string name = ImsakiyePresetNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = $"İmsakiye ({CgHtmlOffsetXBox.Text.Trim()},{CgHtmlOffsetYBox.Text.Trim()})";

        int.TryParse(CgHtmlOffsetXBox.Text.Trim(), out int ox);
        int.TryParse(CgHtmlOffsetYBox.Text.Trim(), out int oy);
        if (!int.TryParse(CgHtmlOpacityBox.Text.Trim(), out int op)) op = 100;
        if (!int.TryParse(CgHtmlFadeBox.Text.Trim(), out int fade)) fade = 400;

        var existing = _settings.ImsakiyePresets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var preset = existing ?? new ImsakiyePresetDto { Name = name };
        preset.Url = CgHtmlUrlBox.Text.Trim();
        preset.OffsetX = ox;
        preset.OffsetY = oy;
        preset.Opacity = Math.Clamp(op, 0, 100);
        preset.FadeMs = Math.Clamp(fade, 0, 5000);

        if (existing == null) _settings.ImsakiyePresets.Add(preset);
        _settings.Save();
        ImsakiyePresetNameBox.Text = "";
        RefreshImsakiyePresetsUi();
        ImsakiyePresetsListBox.SelectedItem = preset;
    }

    private void ImsakiyePresetsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ImsakiyePresetsListBox.SelectedItem is not ImsakiyePresetDto p) return;
        CgHtmlUrlBox.Text = p.Url;
        CgHtmlOffsetXBox.Text = p.OffsetX.ToString();
        CgHtmlOffsetYBox.Text = p.OffsetY.ToString();
        CgHtmlOpacityBox.Text = p.Opacity.ToString();
        CgHtmlFadeBox.Text = p.FadeMs.ToString();
    }

    private async void ApplySelectedImsakiyePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ImsakiyePresetsListBox.SelectedItem is not ImsakiyePresetDto) return;
        if (_rpc.IsConnected) await SendHtmlUpdateAsync(null, true);
    }

    private void DeleteImsakiyePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ImsakiyePresetsListBox.SelectedItem is not ImsakiyePresetDto p) return;
        _settings.ImsakiyePresets.Remove(p);
        _settings.Save();
        RefreshImsakiyePresetsUi();
    }

    // =========================================================================
    // 9. BACKUP / FAILOVER SYSTEM SETTINGS
    // =========================================================================

    private void SaveBackupSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.BackupEngineHost = SetBackupEngineHostBox.Text.Trim();
        if (int.TryParse(SetBackupEnginePortBox.Text.Trim(), out int bp)) _settings.BackupEnginePort = bp;
        if (SetAutoFailoverCheck != null) _settings.AutoFailoverToBackup = SetAutoFailoverCheck.IsChecked == true;
        _settings.BackupControllerUrl = SetBackupControllerBox.Text.Trim();
        _settings.BackupServiceUrl = SetBackupServiceBox.Text.Trim();
        _settings.Save();
        string autoTxt = _settings.AutoFailoverToBackup ? "Otomatik geçiş: AÇIK" : "Otomatik geçiş: KAPALI";
        SetBackupStatusText.Text = $"✓ Yedek sistem adresleri kaydedildi ({_settings.BackupEngineHost}:{_settings.BackupEnginePort} • {autoTxt}).";
        SetBackupStatusText.Foreground = ThemeOkBrush;
    }

    private async void ConnectBackupEngineBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveBackupSettingsBtn_Click(sender, e);
        if (string.IsNullOrWhiteSpace(_settings.BackupEngineHost))
        {
            SetBackupStatusText.Text = "⚠ Önce yedek yayın motoru IP adresini girin.";
            SetBackupStatusText.Foreground = ThemeWarnBrush;
            return;
        }

        if (MessageBox.Show(
                $"Controller bağlantısını YEDEK yayın motoruna ({_settings.BackupEngineHost}:{_settings.BackupEnginePort}) geçirmek istediğinize emin misiniz?\n(Ana motor adresi {_settings.EngineHost} korunur.)",
                "Yedek Yayına Geçiş Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        bool ok = await ConnectToTargetEngineAsync(_settings.BackupEngineHost, _settings.BackupEnginePort, isBackup: true, allowAutoResume: true);
        SetBackupStatusText.Text = ok
            ? $"⚡ Yedek yayın motoruna geçildi ({_settings.BackupEngineHost}:{_settings.BackupEnginePort})."
            : $"⚠ Yedek yayın motoruna ({_settings.BackupEngineHost}:{_settings.BackupEnginePort}) bağlanılamadı.";
        SetBackupStatusText.Foreground = ok ? ThemeOkBrush : ThemeErrBrush;
    }

    // =========================================================================
    // 10. MANUAL ON-DEMAND CLIP TRANSFER (PLAYLIST & SEARCH RIGHT-CLICK MENU)
    // =========================================================================

    private sealed record ManualClipTransferHint(int? MamFileId, string SourcePathHint, long ExpectedSizeBytes);
    private readonly Dictionary<string, ManualClipTransferHint> _manualClipHints = new(StringComparer.OrdinalIgnoreCase);

    private void RememberManualClipHint(string? fileName, int? mamFileId, string? sourcePathHint, long expectedSizeBytes)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        string key = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrEmpty(key)) return;
        string cleanHint = string.IsNullOrWhiteSpace(sourcePathHint)
            ? ""
            : LiberoMamService.RewriteToControllerNas(sourcePathHint);
        _manualClipHints[key] = new ManualClipTransferHint(mamFileId, cleanHint, expectedSizeBytes);
    }

    private async void PreviewSelectedPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistGrid.SelectedItem is not PlaylistItemDto it) return;
        await LoadPlaylistItemIntoPlayerAsync(it, autoPlay: true);
    }

    private void ToggleMarkSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = PlaylistGrid.SelectedItems.OfType<PlaylistItemDto>().ToList();
        if (selected.Count == 0)
        {
            BottomStatusLeft.Text = IsEnglish
                ? "Select a row in the playlist to mark."
                : "İşaretlemek (Mark) için yayın listesinden bir satır seçin.";
            return;
        }

        bool allMarked = selected.All(x => _markedItemIds.Contains(x.Id));
        foreach (var it in selected)
        {
            if (allMarked)
            {
                _markedItemIds.Remove(it.Id);
                it.IsMarked = false;
            }
            else
            {
                _markedItemIds.Add(it.Id);
                it.IsMarked = true;
            }
        }

        PlaylistGrid.Items.Refresh();
        RecalculateRundownTilesAndStartTimes();

        string actionText = allMarked
            ? $"✕ İşaret (Mark) kaldırıldı ({selected.Count} satır)."
            : $"🔖 İşaretlendi (Mark): {selected[0].NameText}" + (selected.Count > 1 ? $" (+{selected.Count - 1})" : "");
        BottomStatusLeft.Text = actionText;
    }

    private void GoToNextMarkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activeNextMarkItemId)) return;
        var target = _playlist.FirstOrDefault(x => x.Id == _activeNextMarkItemId);
        if (target == null) return;
        PlaylistGrid.SelectedItem = target;
        PlaylistGrid.ScrollIntoView(target);
    }

    private void ClearAllMarksBtn_Click(object sender, RoutedEventArgs e)
    {
        _markedItemIds.Clear();
        foreach (var it in _playlist) it.IsMarked = false;
        PlaylistGrid.Items.Refresh();
        RecalculateRundownTilesAndStartTimes();
        BottomStatusLeft.Text = IsEnglish ? "All marks cleared." : "Tüm işaretler (Mark) kaldırıldı.";
    }

    /// <summary>
    /// Detects Live SDI / unrecorded live placeholder entries (e.g. "HASBİHAL_81_CANLI_?????.mxf", Type=="LIVE", RowType=="CANLI")
    /// so Transfer Service NEVER tries to download live streams as MXF files.
    /// </summary>
    internal static bool IsNonTransferableLiveItem(string? itemType, string? rowType, string? title, string? filePathOrName)
    {
        if (string.Equals(itemType, "LIVE", StringComparison.OrdinalIgnoreCase))
            return true;

        static string Norm(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            return s.Replace('İ', 'I').Replace('ı', 'i').ToUpperInvariant();
        }

        string rt = Norm(rowType);
        if (rt.Contains("CANLI") || rt.Contains("LIVE"))
            return true;

        string t = Norm(title);
        string fn = Norm(string.IsNullOrWhiteSpace(filePathOrName) ? "" : Path.GetFileNameWithoutExtension(filePathOrName));

        foreach (string s in new[] { t, fn })
        {
            if (string.IsNullOrEmpty(s)) continue;
            if (s.Contains("????") || s.Contains("???")) return true;
            if (s.Contains("_CANLI") || s.Contains("CANLI_") || s.Contains(" CANLI") || s.Contains("CANLI ") || s == "CANLI")
                return true;
            if (s.Contains("_LIVE") || s.Contains("LIVE_") || s.Contains("LIVE-SDI") || s.Contains("LIVE SDI") || s == "LIVE")
                return true;
        }
        return false;
    }

    private static bool IsTransferableMissingPlaylistItem(PlaylistItemDto x) =>
        (x.FileMissing || x.State == "ERROR") &&
        !string.IsNullOrWhiteSpace(x.FilePath) &&
        !IsNonTransferableLiveItem(x.Type, x.Category, x.Title, x.FilePath);

    private void PlaylistContextMenu_Opening(object sender, RoutedEventArgs e)
    {
        var selAll = PlaylistGrid.SelectedItems.OfType<PlaylistItemDto>().ToList();
        if (selAll.Count == 0)
        {
            CtxToggleMark.IsEnabled = false;
            CtxToggleMark.Header = IsEnglish ? "🔖 Mark (Countdown)" : "🔖 İşaretle (Mark / Kalan Süre)";
        }
        else
        {
            CtxToggleMark.IsEnabled = true;
            bool allMarked = selAll.All(x => _markedItemIds.Contains(x.Id));
            CtxToggleMark.Header = allMarked
                ? (IsEnglish ? "✕ Remove Mark (Ctrl+M)" : "✕ İşareti (Mark) Kaldır — Ctrl+M")
                : (IsEnglish ? "🔖 Mark for Countdown (Ctrl+M)" : "🔖 İşaretle (Mark / Kalan Süre) — Ctrl+M");
        }

        // Always count unique missing clips across the ENTIRE rundown (strictly excluding LIVE/CANLI placeholders!)
        int totalUniqueMissing = _playlist
            .Where(IsTransferableMissingPlaylistItem)
            .Select(x => Path.GetFileName(x.FilePath))
            .Where(fn => !string.IsNullOrWhiteSpace(fn))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (CtxTransferAllMissing != null)
        {
            if (totalUniqueMissing > 0)
            {
                CtxTransferAllMissing.IsEnabled = true;
                CtxTransferAllMissing.Header = IsEnglish
                    ? $"📦 Auto-Transfer All Missing in List ({totalUniqueMissing} clips)"
                    : $"📦 Listedeki Tüm Eksikleri Otomatik Çek ({totalUniqueMissing} klip)";
            }
            else
            {
                CtxTransferAllMissing.IsEnabled = false;
                CtxTransferAllMissing.Header = IsEnglish
                    ? "✓ No Missing Files in Rundown"
                    : "✓ Listede Eksik Dosya Yok";
            }
        }

        var clips = selAll
            .Where(x => !string.IsNullOrWhiteSpace(x.FilePath) && !IsNonTransferableLiveItem(x.Type, x.Category, x.Title, x.FilePath))
            .ToList();

        if (clips.Count == 0)
        {
            CtxTransferClip.IsEnabled = false;
            bool selHasLive = selAll.Any(x => IsNonTransferableLiveItem(x.Type, x.Category, x.Title, x.FilePath));
            CtxTransferClip.Header = selHasLive
                ? (IsEnglish ? "🔴 Live Item (No File Transfer)" : "🔴 Canlı Yayın Satırı (Transfer Edilmez)")
                : (IsEnglish ? "🚀 Transfer Selected File (Select a clip)" : "🚀 Seçili Dosyayı Transfer Et (Klip seçin)");
            return;
        }

        int missingCount = clips.Count(IsTransferableMissingPlaylistItem);
        if (missingCount == 0)
        {
            CtxTransferClip.IsEnabled = false;
            CtxTransferClip.Header = IsEnglish ? "✓ Selected File Already on Server" : "✓ Seçili Dosya Sunucuda Mevcut (Transfer Gerekmez)";
        }
        else
        {
            CtxTransferClip.IsEnabled = true;
            CtxTransferClip.Header = missingCount == 1
                ? (IsEnglish ? "🚀 Transfer Selected File to 206" : "🚀 Seçili Dosyayı Transfer Et")
                : (IsEnglish ? $"🚀 Transfer Selected Missing Files ({missingCount})" : $"🚀 Seçili Eksikleri Transfer Et ({missingCount})");
        }
    }

    private async void TransferSelectedPlaylistItems_Click(object sender, RoutedEventArgs e)
    {
        var selected = PlaylistGrid.SelectedItems
            .OfType<PlaylistItemDto>()
            .Where(x => !string.IsNullOrWhiteSpace(x.FilePath) && !IsNonTransferableLiveItem(x.Type, x.Category, x.Title, x.FilePath))
            .ToList();

        if (selected.Count == 0)
        {
            BottomStatusLeft.Text = "Transfer için yayın listesinden dosya tabanlı bir klip seçin (CANLI satırları aktarılmaz).";
            return;
        }

        // Dosya 206 sunucusunda zaten var ise transfer yapma!
        var targets = selected.Where(IsTransferableMissingPlaylistItem).ToList();
        if (targets.Count == 0)
        {
            BottomStatusLeft.Text = "✓ Seçili dosya(lar) 206 yayın sunucusunda zaten mevcut — transfer yapılmadı.";
            return;
        }

        await QueuePlaylistItemsForTransferAsync(targets, resolvePathsLocally: targets.Count <= 5);
    }

    private async void TransferAllMissingPlaylistItems_Click(object sender, RoutedEventArgs e)
    {
        var missingAll = _playlist
            .Where(IsTransferableMissingPlaylistItem)
            .ToList();

        if (missingAll.Count == 0)
        {
            BottomStatusLeft.Text = "✓ Yayın listesinde aktarılacak eksik klip yok (canlı satırlar hariç).";
            return;
        }

        // Deduplicate by filename while keeping strict top-to-bottom rundown order
        var uniqueTargets = missingAll
            .GroupBy(x => Path.GetFileName(x.FilePath), StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .Select(g => g.First())
            .ToList();

        if (uniqueTargets.Count > 1)
        {
            var ask = MessageBox.Show(
                $"Yayın listesinde {uniqueTargets.Count} adet benzersiz eksik klip ({missingAll.Count} satır) bulundu.\n" +
                $"(Canlı yayın satırları otomatik hariç tutulur; liste sırasıyla yukarıdan aşağıya çekilir.)\n\n" +
                $"Tamamı otomatik transfer kuyruğuna alınıp sağdaki '🚀 Transfer' panelinde takip edilsin mi?",
                "Listedeki Eksikleri Otomatik Çek",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.Yes);
            if (ask != MessageBoxResult.Yes) return;
        }

        await QueuePlaylistItemsForTransferAsync(uniqueTargets, resolvePathsLocally: uniqueTargets.Count <= 5);
    }

    private async Task QueuePlaylistItemsForTransferAsync(List<PlaylistItemDto> targets, bool resolvePathsLocally)
    {
        if (_orch == null || !_orch.IsConfigured)
        {
            MessageBox.Show("Merkez Orchestrator / Transfer API anahtarı (CONTROLLER_API_KEY) ayarlı değil.\nAyarlar panelinden kontrol edin.",
                "Transfer Ayarı Eksik", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Build exact top-to-bottom rundown position map (starting from active/cued row downward so next-to-air is ALWAYS #1!)
        int activeIdx = -1;
        for (int i = 0; i < _playlist.Count; i++)
        {
            if (_playlist[i].State == "ON_AIR" || (!string.IsNullOrEmpty(_lastActiveItemId) && _playlist[i].Id == _lastActiveItemId))
            {
                activeIdx = i;
                break;
            }
        }
        int SortRank(PlaylistItemDto item)
        {
            int idx = _playlist.IndexOf(item);
            if (idx < 0) return int.MaxValue;
            if (activeIdx >= 0)
                return idx >= activeIdx ? (idx - activeIdx) : (_playlist.Count + idx);
            return idx;
        }

        // Filter out any LIVE/CANLI placeholders, sort strictly top-to-bottom, and deduplicate preserving earliest row
        var deduped = targets
            .Where(x => !string.IsNullOrWhiteSpace(x.FilePath) && !IsNonTransferableLiveItem(x.Type, x.Category, x.Title, x.FilePath))
            .OrderBy(SortRank)
            .GroupBy(x => Path.GetFileName(x.FilePath), StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .Select(g => g.First())
            .ToList();

        if (deduped.Count == 0) return;

        BottomStatusLeft.Text = $"🚀 Transfer kuyruğu hazırlanıyor ({deduped.Count} benzersiz eksik klip, liste sırasıyla)...";
        var rowsToQueue = new List<DailySyncRow>(deduped.Count);

        int seqPriority = 0;
        foreach (var it in deduped)
        {
            string fn = Path.GetFileName(it.FilePath);
            if (string.IsNullOrWhiteSpace(fn)) continue;
            string lplId = Path.GetFileNameWithoutExtension(fn);

            int? mamId = null;
            string sourceHint = "";
            long expectedSize = 0;

            if (_manualClipHints.TryGetValue(fn, out var hint))
            {
                mamId = hint.MamFileId;
                sourceHint = hint.SourcePathHint;
                expectedSize = hint.ExpectedSizeBytes;
            }

            var manifestRow = FindManifestMetadataForItem(it);
            if (manifestRow != null)
            {
                mamId ??= manifestRow.MamFileId;
                if (string.IsNullOrWhiteSpace(sourceHint)) sourceHint = manifestRow.SmbHighResPath;
                if (expectedSize <= 0) expectedSize = manifestRow.ExpectedSizeBytes;
            }

            // For single/small selections, optionally pre-resolve path locally; for bulk lists,
            // 202 Transfer Service resolves MAM SQL + 172.30.6.70 Archive directly in parallel without UI lag!
            if (resolvePathsLocally && !mamId.HasValue && string.IsNullOrWhiteSpace(sourceHint))
            {
                var (resolvedPath, _) = await ResolvePreviewFromArchiveOrMamAsync(fn, it.NameText, null, null, manifestRow: manifestRow);
                if (!string.IsNullOrWhiteSpace(resolvedPath))
                    sourceHint = resolvedPath;
            }

            // Strict top-to-bottom priority sequence (00:00:01, 00:00:02, 00:00:03...) so midnight wrap (23:55 -> 00:05)
            // NEVER scrambles Orchestrator's ORDER BY priority_air_time ASC claim order!
            seqPriority++;
            string seqPriorityTime = TimeSpan.FromSeconds(Math.Min(seqPriority, 86399)).ToString(@"hh\:mm\:ss");

            rowsToQueue.Add(new DailySyncRow
            {
                OrderNo = seqPriority,
                LplFileId = lplId,
                TargetFileName = fn,
                Title = it.NameText,
                StartTime = seqPriorityTime,
                MamFileId = mamId,
                SmbHighResPath = sourceHint,
                ExpectedSizeBytes = expectedSize
            });
        }

        await EnqueueManualTransferRowsAsync(rowsToQueue);
    }

    private async void TransferSelectedSearchItems_Click(object sender, RoutedEventArgs e)
    {
        if (_orch == null || !_orch.IsConfigured)
        {
            MessageBox.Show("Merkez Orchestrator / Transfer API anahtarı (CONTROLLER_API_KEY) ayarlı değil.",
                "Transfer Ayarı Eksik", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var rows = new List<DailySyncRow>();
        if (_searchSource == "MAM")
        {
            foreach (var m in MamSearchGrid.SelectedItems.OfType<MamMediaItemDto>())
            {
                string fn = Path.GetFileName(m.FileName);
                if (string.IsNullOrWhiteSpace(fn)) continue;
                RememberManualClipHint(fn, m.FileId, m.HighResPath, 0);
                rows.Add(new DailySyncRow
                {
                    LplFileId = Path.GetFileNameWithoutExtension(fn),
                    TargetFileName = fn,
                    Title = m.Name,
                    StartTime = "00:00:01",
                    MamFileId = m.FileId > 0 ? m.FileId : null,
                    SmbHighResPath = LiberoMamService.RewriteToControllerNas(m.HighResPath)
                });
            }
        }
        else if (_searchSource == "ARCHIVE")
        {
            foreach (var a in ArchiveSearchGrid.SelectedItems.OfType<ArchiveMediaItemDto>())
            {
                string fn = Path.GetFileName(a.FileName);
                if (string.IsNullOrWhiteSpace(fn)) continue;
                RememberManualClipHint(fn, null, a.FullPath, a.FileSizeBytes);
                rows.Add(new DailySyncRow
                {
                    LplFileId = Path.GetFileNameWithoutExtension(fn),
                    TargetFileName = fn,
                    Title = Path.GetFileNameWithoutExtension(fn),
                    StartTime = "00:00:01",
                    SmbHighResPath = a.FullPath,
                    ExpectedSizeBytes = a.FileSizeBytes
                });
            }
        }

        if (rows.Count == 0)
        {
            SearchStatusText.Text = "Transfer için listeden bir klip seçin.";
            return;
        }

        await EnqueueManualTransferRowsAsync(rows);
    }

    private async Task EnqueueManualTransferRowsAsync(List<DailySyncRow> rows)
    {
        if (_orch == null || rows.Count == 0) return;

        // Strictly isolate transfers to THIS controller's channel (HD -> Semerkand_HD, WAY -> Semerkand_WAY)
        string bDate = DateTime.Today.ToString("yyyy-MM-dd");
        string channel = _settings.PlaylistChannelCode;

        var (ok, msg, jobs) = await _orch.EnqueueTransfersAsync(
            playlistId: null,
            broadcastDate: bDate,
            channelCode: channel,
            rows: rows,
            force: true);

        if (!ok)
        {
            _ctrlLog.Error("Transfer", $"Manuel transfer kuyruğa alınamadı: {msg}");
            BottomStatusLeft.Text = $"✖ Transfer hatası: {msg}";
            MessageBox.Show(msg, "Transfer Kuyruk Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string fileList = string.Join(", ", rows.Take(3).Select(r => r.TargetFileName));
        if (rows.Count > 3) fileList += $" (+{rows.Count - 3})";

        _ctrlLog.Info("Transfer", $"Manuel transfer kuyruğa alındı ({rows.Count} klip): {fileList} -> {msg}");
        BottomStatusLeft.Text = $"🚀 Transfer başlatıldı ({rows.Count} klip): {fileList}";
        SearchStatusText.Text = $"🚀 Transfer kuyruğunda: {fileList}";

        _mainTransferErrorDismissed = false;
        if (IsToolWindowOpen("DAILYSYNC"))
            _ = RefreshDailyTransferStatusesAsync();

        // Automatically open right-hand Transfer panel so operator sees queued/active jobs live!
        if (!IsToolWindowOpen("TRANSFERS") && !_floatingWindows.ContainsKey("TRANSFERS"))
            await OpenToolWindowAsync("TRANSFERS");

        await RefreshTransferMonitorAsync();
        _ = RefreshTransferLogsAsync();
        var trackedNames = rows.Select(r => r.TargetFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var trackedIds = jobs.Select(j => j.Id).ToHashSet();
        _ = TrackManualTransfersAsync(bDate, channel, trackedIds, trackedNames);
    }

    private void DismissMainTransferBarBtn_Click(object sender, RoutedEventArgs e)
    {
        _mainTransferErrorDismissed = true;
        MainActiveTransferBar.Visibility = Visibility.Collapsed;
    }

    // =========================================================================
    // 11. ANIMATED LIVE TRANSFER MONITOR PANEL + BOTTOM PILL + AUDIT LOGGING
    // =========================================================================

    private void InitializeTransferMonitor()
    {
        _transferAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _transferAnimTimer.Tick += (_, _) =>
        {
            _transferAnimPhase = (_transferAnimPhase + 1) % 6;
            double op = _transferAnimPhase switch
            {
                0 => 1.0,
                1 => 0.85,
                2 => 0.55,
                3 => 0.35,
                4 => 0.55,
                _ => 0.85
            };
            TransferAnimDot.Opacity = op;
            BottomTransferAnimDot.Opacity = op;
            MainTransferDot.Opacity = op;
        };

        _transferPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _transferPollTimer.Tick += async (_, _) => await RefreshTransferMonitorAsync();
        _transferPollTimer.Start();
    }

    private async void BottomTransferPill_Click(object sender, MouseButtonEventArgs e)
    {
        await OpenToolWindowAsync("TRANSFERS");
        await RefreshTransferMonitorAsync();
        await RefreshTransferLogsAsync();
    }

    private async Task RefreshTransferMonitorAsync()
    {
        if (_orch == null || !_orch.IsConfigured || _transferMonitorBusy) return;
        _transferMonitorBusy = true;
        try
        {
            // Strictly isolate Transfer panel to THIS controller's channel (WAY shows ONLY WAY, HD shows ONLY HD!)
            string channel = _settings.PlaylistChannelCode;
            var rawJobs = (await _orch.GetRecentTransfersAsync(channel, limit: 150))
                .Where(j => string.Equals(j.ChannelCode, channel, StringComparison.OrdinalIgnoreCase))
                .ToList();

            DateTime nowUtc = DateTime.UtcNow;
            DateTime recentCutoffUtc = nowUtc.AddHours(-24);
            string activeBDate = _currentManifest?.BroadcastDate ?? DateTime.Today.ToString("yyyy-MM-dd");

            static bool IsJobRecentOrActive(OrchestratorTransferJobDto j, DateTime cutoffUtc, string curBDate)
            {
                if (j.Status is "COPYING" or "VERIFYING" or "QUEUED" or "CLAIMED" or "DEFERRED_ON_AIR")
                    return true;
                if (string.Equals(j.BroadcastDate, curBDate, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (DateTimeOffset.TryParse(j.UpdatedAt, out var upd) && upd.UtcDateTime >= cutoffUtc)
                    return true;
                if (DateTimeOffset.TryParse(j.CreatedAt, out var crt) && crt.UtcDateTime >= cutoffUtc)
                    return true;
                return false;
            }

            // Her dosya için en güncel iş kaydını al (eski bir HATA daha sonra COMPLETED/ALREADY_EXISTS olduysa artık hata sayılmaz!)
            // İptal edilenler (CANCELLED) de son 24 saatte görünsün ki operatör görüp gerekirse 'Tekrar Dene' diyebilsin.
            // 24 saatten eski geçmiş test hatalarını canlı transfer şeridine yansıtma.
            var transferredOnly = rawJobs
                .GroupBy(j => j.TargetFileName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Id).First())
                .Where(j => !string.Equals(j.Status, "ALREADY_EXISTS", StringComparison.OrdinalIgnoreCase))
                .Where(j => IsJobRecentOrActive(j, recentCutoffUtc, activeBDate))
                .ToList();

            var items = new List<TransferMonitorItemDto>(transferredOnly.Count);
            var completedDurations = new List<double>();
            var activeSpeeds = new List<double>();
            bool anyNewlyCompleted = false;

            foreach (var j in transferredOnly)
            {
                long totalBytes = j.TotalBytes > 0 ? j.TotalBytes : j.ExpectedSizeBytes;
                long copiedBytes = j.Status == "COMPLETED" && totalBytes > 0
                    ? totalBytes
                    : (j.BytesCopied > 0 ? j.BytesCopied : (totalBytes > 0 ? (long)(totalBytes * (j.ProgressPct / 100.0)) : 0));

                double elapsedSec = ComputeJobElapsedSeconds(j, nowUtc);
                if (j.Status == "COMPLETED" && elapsedSec > 0.2)
                    completedDurations.Add(elapsedSec);
                if (j.Status == "COPYING" && j.SpeedMbps >= 0.1)
                    activeSpeeds.Add(j.SpeedMbps);

                double? etaSec = null;
                if (j.Status == "COPYING" && j.SpeedMbps >= 0.1 && totalBytes > copiedBytes)
                {
                    double remMb = (totalBytes - copiedBytes) / (1024.0 * 1024.0);
                    etaSec = remMb / j.SpeedMbps;
                }

                var errInfo = TransferErrorCatalog.Classify(j.Status, j.LastError);
                var dto = new TransferMonitorItemDto
                {
                    JobId = j.Id,
                    TargetFileName = j.TargetFileName,
                    Status = j.Status,
                    ProgressPct = j.ProgressPct,
                    SpeedMbps = j.SpeedMbps,
                    BytesCopied = copiedBytes,
                    TotalBytes = totalBytes,
                    ElapsedSeconds = elapsedSec,
                    EtaSeconds = etaSec,
                    ErrorText = TranslateErrorToTurkish(j.LastError),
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

                // Audit logging on state transitions with explicit TRF-xxx codes
                if (!_transferInitialSeedDone)
                {
                    _loggedTransferStates[j.Id] = j.Status;
                }
                else
                {
                    _loggedTransferStates.TryGetValue(j.Id, out string? prev);
                    if (!string.Equals(prev, j.Status, StringComparison.OrdinalIgnoreCase))
                    {
                        _loggedTransferStates[j.Id] = j.Status;
                        if (j.Status == "COPYING")
                        {
                            _ctrlLog.Info("Transfer", $"[RUN] Aktarım başladı (#{dto.JobId}): {dto.TargetFileName} ({dto.SizeText})");
                        }
                        else if (j.Status == "COMPLETED")
                        {
                            anyNewlyCompleted = true;
                            _ctrlLog.Info("Transfer", $"[OK] Aktarım tamamlandı (#{dto.JobId}): {dto.TargetFileName} ({dto.SizeText} | Süre: {dto.TimeEtaText} | Ort. Hız: {dto.SpeedText})");
                        }
                        else if (j.Status == "CANCELLED")
                        {
                            _ctrlLog.Warn("Transfer", $"[TRF-402] Aktarım iptal edildi (#{dto.JobId}): {dto.TargetFileName}");
                        }
                        else if (j.Status is "DEAD_LETTER" or "FAILED_RETRY")
                        {
                            _ctrlLog.Warn("Transfer", $"[{dto.ErrorCode}] Aktarım hatası (#{dto.JobId}): {dto.TargetFileName} — {dto.ErrorTitle} ({dto.RawError})");
                        }
                    }
                }
            }
            _transferInitialSeedDone = true;

            // Sort: Active copying first -> Queued in STRICT top-to-bottom list order (JobId ASC) -> Errors -> Cancelled -> Recently Completed
            var ordered = items
                .OrderBy(i => i.IsActive ? 0 : (i.IsQueued ? 1 : (i.IsError ? 2 : (i.IsCancelled ? 3 : 4))))
                .ThenBy(i => i.IsQueued ? i.JobId : -i.JobId)
                .Take(100)
                .ToList();

            _transferMonitorAllItems = ordered;

            double avgDurationSec = completedDurations.Count > 0 ? completedDurations.Average() : 0.0;
            double totalActiveSpeedMbps = activeSpeeds.Count > 0 ? activeSpeeds.Sum() : 0.0;
            double avgSpeedMbps = activeSpeeds.Count > 0
                ? activeSpeeds.Average()
                : ordered.Where(i => i.IsDone && i.ElapsedSeconds > 0.2 && i.TotalBytes > 0)
                         .Select(i => (i.TotalBytes / (1024.0 * 1024.0)) / i.ElapsedSeconds)
                         .DefaultIfEmpty(0.0)
                         .Average();

            int activeCount = ordered.Count(i => i.IsActive);
            int queuedCount = ordered.Count(i => i.IsQueued);
            int doneCount = ordered.Count(i => i.IsDone);
            int cancelCount = ordered.Count(i => i.IsCancelled);
            int errCount = ordered.Count(i => i.IsError);
            bool anyRunning = activeCount > 0 || queuedCount > 0;

            // Overall byte / job progress & accurate combined-throughput remaining ETA
            long sumTotalBytes = ordered.Where(i => i.IsActive || i.IsQueued || i.IsDone).Sum(i => i.TotalBytes);
            long sumCopiedBytes = ordered.Where(i => i.IsActive || i.IsQueued || i.IsDone).Sum(i => i.BytesCopied);
            double overallPct = sumTotalBytes > 0
                ? Math.Clamp((sumCopiedBytes * 100.0) / sumTotalBytes, 0.0, 100.0)
                : (ordered.Count > 0 ? Math.Clamp((doneCount * 100.0) / ordered.Count, 0.0, 100.0) : 0.0);

            double totalEtaSec = 0;
            if (anyRunning)
            {
                long remBytes = Math.Max(0, sumTotalBytes - sumCopiedBytes);
                double effectiveThroughputMbps = totalActiveSpeedMbps >= 0.5 ? totalActiveSpeedMbps : avgSpeedMbps;
                if (remBytes > 0 && effectiveThroughputMbps >= 0.5)
                    totalEtaSec = (remBytes / (1024.0 * 1024.0)) / effectiveThroughputMbps;
                else if (avgDurationSec > 0)
                    totalEtaSec = ((activeCount + queuedCount) * avgDurationSec) / Math.Max(1, activeCount);
            }

            ApplyTransferFilterToGrid();

            TransferCountsText.Text = errCount > 0
                ? $"Aktif: {activeCount} • Kuyruk: {queuedCount} • Biten: {doneCount} • Hata: {errCount}"
                : (cancelCount > 0
                    ? $"Aktif: {activeCount} • Kuyruk: {queuedCount} • Biten: {doneCount} • İptal: {cancelCount}"
                    : $"Aktif: {activeCount} • Kuyruk: {queuedCount} • Biten: {doneCount}");

            if (DailyTransferQuickSummaryText != null)
            {
                DailyTransferQuickSummaryText.Text = anyRunning
                    ? $"📦 Aktarılıyor ({activeCount + queuedCount} dosya) • Hız: {totalActiveSpeedMbps:F1} MB/s"
                    : (errCount > 0 ? $"⚠ {errCount} hatalı transfer var — kodları ve logları görmek için açın."
                        : $"✓ Aktif transfer yok (Son 24s: {doneCount} tamamlandı)");
            }

            if (anyRunning)
            {
                var cur = ordered.FirstOrDefault(i => i.IsActive) ?? ordered.FirstOrDefault(i => i.IsQueued);
                _currentMainActiveJobId = cur?.JobId ?? 0;
                bool indeterminate = cur != null && (cur.Status is "CLAIMED" or "VERIFYING" || (cur.Status == "COPYING" && cur.ProgressPct <= 0.5));
                TransferOverallProgressBar.IsIndeterminate = indeterminate;
                if (!indeterminate) TransferOverallProgressBar.Value = overallPct;
                TransferAnimDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
                if (_transferAnimTimer != null && !_transferAnimTimer.IsEnabled) _transferAnimTimer.Start();

                string speedPart = totalActiveSpeedMbps >= 0.1
                    ? (activeCount > 1 ? $"Toplam Hız: {totalActiveSpeedMbps:F1} MB/s" : $"Hız: {totalActiveSpeedMbps:F1} MB/s")
                    : "Hız: hesaplanıyor...";
                string avgPart = avgDurationSec > 0 ? $"Ort. Süre: {TransferMonitorItemDto.FormatDuration(avgDurationSec)}" : "Ort. Süre: --";
                string bytesPart = sumTotalBytes > 0 ? $"{TransferMonitorItemDto.FormatBytes(sumCopiedBytes)} / {TransferMonitorItemDto.FormatBytes(sumTotalBytes)}" : "";
                TransferMetricsSummaryText.Text = string.IsNullOrEmpty(bytesPart)
                    ? $"⚡ {speedPart}  •  {avgPart}"
                    : $"⚡ {speedPart}  •  {avgPart}  •  {bytesPart}";

                TransferEtaBadge.Visibility = Visibility.Visible;
                TransferEtaHighlightText.Text = totalEtaSec > 0
                    ? $"⏳ KALAN: ~{TransferMonitorItemDto.FormatDuration(totalEtaSec)}"
                    : "⏳ KALAN: Hesaplanıyor...";

                // Bottom animated pill
                BottomTransferPill.Visibility = Visibility.Visible;
                BottomTransferProgressBar.IsIndeterminate = indeterminate;
                if (!indeterminate) BottomTransferProgressBar.Value = cur?.BarValue ?? overallPct;
                string curName = cur != null ? (cur.TargetFileName.Length > 24 ? cur.TargetFileName.Substring(0, 24) + "…" : cur.TargetFileName) : "";
                string curEta = totalEtaSec > 0 ? $" • Kalan ~{TransferMonitorItemDto.FormatDuration(totalEtaSec)}" : "";
                string curSpd = totalActiveSpeedMbps >= 0.1 ? $" • {totalActiveSpeedMbps:F0} MB/s" : "";
                BottomTransferPillText.Text = cur != null
                    ? $"Aktarılıyor ({activeCount + queuedCount}): {curName} %{cur.BarValue:F0}{curSpd}{curEta}"
                    : $"Aktarılıyor ({activeCount + queuedCount})...";

                // Main Playout Deck live transfer strip (immediately visible even if Transfer panel is closed!)
                _mainTransferErrorDismissed = false;
                MainActiveTransferBar.Visibility = Visibility.Visible;
                MainActiveTransferBar.Background = new SolidColorBrush(Color.FromRgb(15, 41, 30));
                MainActiveTransferBar.BorderBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
                MainTransferDot.Fill = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                MainTransferLabelText.Text = activeCount > 0 ? "📦 AKTARILIYOR" : "⏳ TRANSFER SIRADA";
                MainTransferLabelText.Foreground = new SolidColorBrush(Color.FromRgb(134, 239, 172));
                MainTransferFileText.Text = cur?.TargetFileName ?? $"{activeCount + queuedCount} dosya sırada";
                MainTransferProgressBar.IsIndeterminate = indeterminate;
                if (!indeterminate) MainTransferProgressBar.Value = cur?.BarValue ?? overallPct;
                MainTransferPctText.Text = cur?.ProgressLabel ?? $"{overallPct:F0}%";
                string extraQ = (activeCount + queuedCount) > 1 ? $" • +{activeCount + queuedCount - 1} sırada" : "";
                string mSpd = totalActiveSpeedMbps >= 0.1 ? $"{totalActiveSpeedMbps:F1} MB/s" : "Hazırlanıyor...";
                MainTransferSpeedText.Text = $"{mSpd}{extraQ}";
                MainTransferSpeedText.Foreground = new SolidColorBrush(Color.FromRgb(167, 243, 208));
                MainTransferEtaPill.Visibility = Visibility.Visible;
                MainTransferEtaText.Text = totalEtaSec > 0
                    ? $"⏳ ~{TransferMonitorItemDto.FormatDuration(totalEtaSec)}"
                    : "⏳ Hesaplanıyor...";
                BtnStopMainTransfer.Visibility = _currentMainActiveJobId > 0 ? Visibility.Visible : Visibility.Collapsed;
                BtnDismissMainTransferBar.Visibility = Visibility.Collapsed;
            }
            else
            {
                _currentMainActiveJobId = 0;
                _transferAnimTimer?.Stop();
                TransferAnimDot.Opacity = 1.0;
                MainTransferDot.Opacity = 1.0;
                TransferAnimDot.Fill = errCount > 0
                    ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                    : (doneCount > 0 ? new SolidColorBrush(Color.FromRgb(34, 197, 94)) : new SolidColorBrush(Color.FromRgb(100, 116, 139)));
                TransferOverallProgressBar.IsIndeterminate = false;
                TransferOverallProgressBar.Value = doneCount > 0 ? 100.0 : 0.0;
                TransferEtaBadge.Visibility = Visibility.Collapsed;
                BottomTransferPill.Visibility = Visibility.Collapsed;
                BtnStopMainTransfer.Visibility = Visibility.Collapsed;

                var errItem = ordered.FirstOrDefault(i => i.IsError);
                if (errItem != null)
                {
                    if (errItem.JobId != _lastMainTransferErrJobId)
                    {
                        _lastMainTransferErrJobId = errItem.JobId;
                        _mainTransferErrorDismissed = false;
                    }
                    if (!_mainTransferErrorDismissed)
                    {
                        MainActiveTransferBar.Visibility = Visibility.Visible;
                        MainActiveTransferBar.Background = new SolidColorBrush(Color.FromRgb(69, 10, 10));
                        MainActiveTransferBar.BorderBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                        MainTransferDot.Fill = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                        MainTransferLabelText.Text = $"⚠ [{errItem.ErrorCode}] HATA ({errCount})";
                        MainTransferLabelText.Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165));
                        MainTransferFileText.Text = errItem.TargetFileName;
                        MainTransferProgressBar.IsIndeterminate = false;
                        MainTransferProgressBar.Value = 0;
                        MainTransferPctText.Text = errItem.ErrorCode;
                        MainTransferSpeedText.Text = errItem.ErrorTitle;
                        MainTransferSpeedText.Foreground = new SolidColorBrush(Color.FromRgb(254, 202, 202));
                        MainTransferEtaPill.Visibility = Visibility.Collapsed;
                        BtnDismissMainTransferBar.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    MainActiveTransferBar.Visibility = Visibility.Collapsed;
                }

                if (ordered.Count == 0)
                {
                    TransferMetricsSummaryText.Text = "Son 24 saatte transfer kaydı yok — sağ tık 'Dosyayı Transfer Et' veya 'Eksikleri Aktar' ile gönderilen dosyalar burada listelenir.";
                }
                else
                {
                    string avgPart = avgDurationSec > 0 ? $"Ort. Süre: {TransferMonitorItemDto.FormatDuration(avgDurationSec)}" : "Ort. Süre: --";
                    string spdPart = avgSpeedMbps >= 0.1 ? $"Ort. Hız: {avgSpeedMbps:F1} MB/s" : "";
                    string totalPart = sumTotalBytes > 0 ? $"Toplam Aktarılan: {TransferMonitorItemDto.FormatBytes(sumTotalBytes)}" : "";
                    TransferMetricsSummaryText.Text = string.Join("  •  ", new[] { $"✓ {doneCount} dosya aktarıldı", avgPart, spdPart, totalPart }.Where(s => !string.IsNullOrEmpty(s)));
                }
            }

            // Update dedicated 🚀 Transfer rail button dot + numeric badge!
            UpdateTransferRailBadge(activeCount + queuedCount, errCount);

            // Sync Liste rail badge too (keeps Liste focused on daily missing rows)
            UpdateDailySyncRailBadge(anyRunning, errCount);

            // Adaptive polling interval: 2s when active or Transfer/Liste open, 6s when idle
            if (_transferPollTimer != null)
            {
                var targetInterval = (anyRunning || IsToolWindowOpen("TRANSFERS") || IsToolWindowOpen("DAILYSYNC"))
                    ? TimeSpan.FromSeconds(2)
                    : TimeSpan.FromSeconds(6);
                if (_transferPollTimer.Interval != targetInterval)
                    _transferPollTimer.Interval = targetInterval;
            }

            if (IsToolWindowOpen("TRANSFERS"))
            {
                _ = RefreshTransferLogsAsync();
            }

            if (anyNewlyCompleted && _rpc.IsConnected)
            {
                await _rpc.CallAsync("playlist.verify_files");
                await RefreshPlaylistAsync();
                if (IsToolWindowOpen("PROPERTIES")) PopulateSelectedItemProperties();
            }
        }
        catch { }
        finally
        {
            _transferMonitorBusy = false;
        }
    }

    private void UpdateTransferRailBadge(int runningCount, int errCount)
    {
        if (errCount > 0)
        {
            RailTransferBadge.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            RailTransferBadgeText.Text = errCount > 99 ? "99+" : errCount.ToString();
            RailTransferBadge.Visibility = Visibility.Visible;
            DotRailTransfers.Visibility = Visibility.Collapsed;
            WinTransfersDot.Background = new SolidColorBrush(Color.FromRgb(239, 68, 68));
        }
        else if (runningCount > 0)
        {
            RailTransferBadge.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            RailTransferBadgeText.Text = runningCount > 99 ? "99+" : runningCount.ToString();
            RailTransferBadge.Visibility = Visibility.Visible;
            DotRailTransfers.Visibility = Visibility.Collapsed;
            WinTransfersDot.Background = new SolidColorBrush(Color.FromRgb(34, 197, 94));
        }
        else
        {
            RailTransferBadge.Visibility = Visibility.Collapsed;
            DotRailTransfers.Visibility = Visibility.Visible;
            DotRailTransfers.Background = new SolidColorBrush(Color.FromRgb(55, 71, 79));
            DotRailTransfers.BorderBrush = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            WinTransfersDot.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        }
    }

    private void ApplyTransferFilterToGrid()
    {
        long? prevSelectedJobId = (TransferQueueGrid.SelectedItem as TransferMonitorItemDto)?.JobId;

        IEnumerable<TransferMonitorItemDto> filtered = _transferFilterMode switch
        {
            "ACTIVE" => _transferMonitorAllItems.Where(i => i.IsActive || i.IsQueued),
            "ERROR" => _transferMonitorAllItems.Where(i => i.IsError),
            "DONE" => _transferMonitorAllItems.Where(i => i.IsDone || i.IsCancelled),
            _ => _transferMonitorAllItems
        };

        _transferMonitorItems.Clear();
        foreach (var item in filtered) _transferMonitorItems.Add(item);

        if (prevSelectedJobId.HasValue)
        {
            var restored = _transferMonitorItems.FirstOrDefault(x => x.JobId == prevSelectedJobId.Value);
            if (restored != null)
            {
                TransferQueueGrid.SelectedItem = restored;
                UpdateSelectedTransferDiagnostic(restored);
                return;
            }
        }
        UpdateSelectedTransferDiagnostic(TransferQueueGrid.SelectedItem as TransferMonitorItemDto);
    }

    private void TransferFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        _transferFilterMode = mode;

        var res = Application.Current.Resources;
        var activeBg = new SolidColorBrush(Color.FromRgb(29, 78, 216));
        var idleBg = (Brush)res["BtnBg"];
        var idleFg = (Brush)res["TextPrimary"];

        foreach (var b in new[] { TrfFilterAllBtn, TrfFilterActiveBtn, TrfFilterErrorBtn, TrfFilterDoneBtn })
        {
            bool match = string.Equals(b.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase);
            b.Background = match ? activeBg : idleBg;
            b.Foreground = match ? Brushes.White : idleFg;
        }
        ApplyTransferFilterToGrid();
    }

    private void TransferQueueGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectedTransferDiagnostic(TransferQueueGrid.SelectedItem as TransferMonitorItemDto);
    }

    private void UpdateSelectedTransferDiagnostic(TransferMonitorItemDto? item)
    {
        if (BtnCancelSelectedTransfer != null)
            BtnCancelSelectedTransfer.IsEnabled = item != null && item.CanCancel;
        if (BtnRetrySelectedTransfer != null)
            BtnRetrySelectedTransfer.IsEnabled = item != null && item.CanRetry;

        if (item == null)
        {
            TransferDiagCodeBadge.Background = new SolidColorBrush(Color.FromRgb(30, 58, 95));
            TransferDiagCodeText.Text = "INFO";
            TransferDiagTitleText.Text = "Hata kodu ve teknik çıktı için yukarıdan bir transfer seçin";
            TransferDiagHintText.Text = "İpucu: Bir transfer hata verdiğinde burada TRF-xxx kodu, sebebi ve çözüm önerisi görünür.";
            TransferDiagRawBox.Text = "[BEKLENİYOR] Seçili transfer teknik çıktısı burada kod formatında gösterilir.";
            return;
        }

        TransferDiagCodeText.Text = item.ErrorCode;
        TransferDiagCodeBadge.Background = item.IsError
            ? new SolidColorBrush(Color.FromRgb(185, 28, 28))
            : (item.IsDone ? new SolidColorBrush(Color.FromRgb(21, 128, 61))
                : (item.IsActive ? new SolidColorBrush(Color.FromRgb(2, 132, 199))
                    : (item.IsCancelled ? new SolidColorBrush(Color.FromRgb(100, 116, 139))
                        : new SolidColorBrush(Color.FromRgb(180, 83, 9)))));

        TransferDiagTitleText.Text = $"{item.ErrorTitle} — {item.TargetFileName}";
        TransferDiagHintText.Text = $"Çözüm / Bilgi: {item.ActionHint}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"CODE={item.ErrorCode} | JOB=#{item.JobId} | STATUS={item.Status} | ATTEMPT={item.AttemptCount}/{item.MaxAttempts}");
        sb.AppendLine($"FILE={item.TargetFileName} | SIZE={item.SizeText} | SPEED={item.SpeedText} | DATE={item.BroadcastDate}");
        if (!string.IsNullOrWhiteSpace(item.SourcePathHint) || item.MamFileId.HasValue)
            sb.AppendLine($"SOURCE={(string.IsNullOrWhiteSpace(item.SourcePathHint) ? "(MAM DB)" : item.SourcePathHint)} | MAM_ID={(item.MamFileId?.ToString() ?? "-")}");
        if (!string.IsNullOrWhiteSpace(item.RawError))
            sb.AppendLine($"RAW_ERROR={item.RawError}");
        else if (!string.IsNullOrWhiteSpace(item.ErrorText))
            sb.AppendLine($"DETAIL={item.ErrorText}");
        TransferDiagRawBox.Text = sb.ToString().TrimEnd();
    }

    private void CopySelectedTransferDiagBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TransferDiagRawBox.Text)) return;
        try
        {
            Clipboard.SetText(TransferDiagRawBox.Text);
            TransferActionFeedbackText.Text = "✓ Hata kodu çıktısı kopyalandı";
        }
        catch { }
    }

    private async void RefreshTransfersPanelBtn_Click(object sender, RoutedEventArgs e)
    {
        TransferActionFeedbackText.Text = "Yenileniyor...";
        await RefreshTransferMonitorAsync();
        await RefreshTransferLogsAsync();
        TransferActionFeedbackText.Text = $"✓ Güncellendi ({DateTime.Now:HH:mm:ss})";
    }

    private async void StopMainActiveTransferBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_orch == null || _currentMainActiveJobId <= 0) return;
        long jobId = _currentMainActiveJobId;
        var item = _transferMonitorAllItems.FirstOrDefault(x => x.JobId == jobId);
        string fname = item?.TargetFileName ?? $"İş #{jobId}";

        if (MessageBox.Show(
                $"Aktif transferi durdurmak / iptal etmek istediğinize emin misiniz?\n\nDosya: {fname}\nİş No: #{jobId}\n\nNot: Kopyalanan yarım .tmp dosyası 202 servisi tarafından otomatik silinir.",
                "Transfer Durdur / İptal Et", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var (ok, msg) = await _orch.CancelTransferAsync(jobId);
        _ctrlLog.Warn("Transfer", $"[TRF-402] Operatör ana şeritten transferi durdurdu (#{jobId} {fname}): {msg}");
        BottomStatusLeft.Text = ok ? $"⏹ Transfer durduruldu: {fname}" : $"⚠ Durdurma hatası: {msg}";
        await RefreshTransferMonitorAsync();
        if (IsToolWindowOpen("DAILYSYNC")) await RefreshDailyTransferStatusesAsync();
    }

    private async void CancelSelectedTransferBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_orch == null || TransferQueueGrid.SelectedItem is not TransferMonitorItemDto item)
        {
            TransferActionFeedbackText.Text = "İptal için tablodan bir transfer seçin.";
            return;
        }
        if (!item.CanCancel)
        {
            TransferActionFeedbackText.Text = $"#{item.JobId} zaten {item.StatusBadge}.";
            return;
        }

        if (MessageBox.Show(
                $"Bu transferi durdurmak / iptal etmek istediğinize emin misiniz?\n\nDosya: {item.TargetFileName}\nDurum: {item.StatusBadge} (İş #{item.JobId})",
                "Transfer İptal Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var (ok, msg) = await _orch.CancelTransferAsync(item.JobId);
        TransferActionFeedbackText.Text = msg;
        _ctrlLog.Warn("Transfer", $"[TRF-402] Seçili transfer durduruldu/iptal edildi (#{item.JobId} {item.TargetFileName}): {msg}");
        await RefreshTransferMonitorAsync();
        await RefreshTransferLogsAsync();
        if (IsToolWindowOpen("DAILYSYNC")) await RefreshDailyTransferStatusesAsync();
    }

    private async void RetrySelectedTransferBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_orch == null || TransferQueueGrid.SelectedItem is not TransferMonitorItemDto item)
        {
            TransferActionFeedbackText.Text = "Tekrar denemek için bir satır seçin.";
            return;
        }
        if (!item.CanRetry)
        {
            TransferActionFeedbackText.Text = $"#{item.JobId} şu an tekrar denenemez ({item.StatusBadge}).";
            return;
        }

        var (ok, msg) = await _orch.RetryTransferAsync(item.JobId);
        TransferActionFeedbackText.Text = msg;
        _ctrlLog.Info("Transfer", $"[RETRY] Transfer yeniden kuyruğa alındı (#{item.JobId} {item.TargetFileName}): {msg}");
        await RefreshTransferMonitorAsync();
        await RefreshTransferLogsAsync();
        if (IsToolWindowOpen("DAILYSYNC")) await RefreshDailyTransferStatusesAsync();
    }

    private async void CancelAllActiveTransfersBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_orch == null) return;
        var activeJobs = _transferMonitorAllItems.Where(i => i.IsActive || i.IsQueued).ToList();
        if (activeJobs.Count == 0)
        {
            TransferActionFeedbackText.Text = "Durdurulacak aktif veya sıradaki transfer yok.";
            return;
        }

        if (MessageBox.Show(
                $"Aktif ve sırada bekleyen TÜM transferleri ({activeJobs.Count} iş) durdurmak / iptal etmek istediğinize emin misiniz?",
                "Tüm Transferleri Durdur", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        int cancelled = 0;
        foreach (var j in activeJobs)
        {
            var (ok, _) = await _orch.CancelTransferAsync(j.JobId);
            if (ok) cancelled++;
        }

        string note = $"⛔ {cancelled}/{activeJobs.Count} transfer durduruldu / iptal edildi (TRF-402).";
        TransferActionFeedbackText.Text = note;
        BottomStatusLeft.Text = note;
        _ctrlLog.Warn("Transfer", $"[TRF-402] Operatör toplu iptal yaptı: {cancelled}/{activeJobs.Count} iş durduruldu.");
        await RefreshTransferMonitorAsync();
        await RefreshTransferLogsAsync();
        if (IsToolWindowOpen("DAILYSYNC")) await RefreshDailyTransferStatusesAsync();
    }

    private async void ClearFinishedTransfersBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_orch == null || !_orch.IsConfigured)
        {
            TransferActionFeedbackText.Text = "Orchestrator bağlantısı yapılandırılmamış.";
            return;
        }

        string channel = _settings.PlaylistChannelCode;
        var ask = MessageBox.Show(
            $"'{channel}' kanalına ait tamamlanmış, iptal edilmiş ve hatalı transfer kayıtları transfer alanından temizlensin mi?\n\n" +
            $"(Devam eden / sıradaki aktif transferlere KESİNLİKLE dokunulmaz.)",
            "Transfer Alanını Temizle",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);
        if (ask != MessageBoxResult.Yes) return;

        var (ok, deleted, msg) = await _orch.ClearFinishedTransfersAsync(channel, includeErrors: true);
        if (ok)
        {
            TransferActionFeedbackText.Text = msg;
            BottomStatusLeft.Text = msg;
            _ctrlLog.Info("Transfer", $"Transfer alanı temizlendi ({channel}): {deleted} kayıt silindi.");
            _mainTransferErrorDismissed = true;
            await RefreshTransferMonitorAsync();
            await RefreshTransferLogsAsync();
        }
        else
        {
            // Graceful local UI clear if Orchestrator API has not been updated yet (HTTP 404/405)
            var kept = _transferMonitorAllItems.Where(i => i.IsActive || i.IsQueued).ToList();
            int hiddenLocal = _transferMonitorAllItems.Count - kept.Count;
            _transferMonitorAllItems = kept;
            ApplyTransferFilterToGrid();
            TransferActionFeedbackText.Text = $"🧹 Ekrandan {hiddenLocal} biten kayıt gizlendi (API kalıcı temizlik için 100.82 güncellenmeli: {msg}).";
            _ctrlLog.Warn("Transfer", $"API /transfers/clear yanıtı: {msg} — yerel görünüm temizlendi ({hiddenLocal}).");
        }
    }

    private async void CleanupUnusedClipsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Disk temizliği için önce Yayın Motoru (206) bağlı olmalıdır.", "Bağlı Değil", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (DailyCleanupClipsBtn != null)
        {
            DailyCleanupClipsBtn.IsEnabled = false;
            DailyCleanupClipsBtn.Content = "⏳ Analiz...";
        }

        try
        {
            string channel = string.IsNullOrWhiteSpace(DailySyncChannelCombo?.Text)
                ? _settings.PlaylistChannelCode
                : DailySyncChannelCombo.Text.Trim();

            BottomStatusLeft.Text = $"🧹 Kullanılmayan klipler analiz ediliyor ({channel} — bugün/yarın listeleri korunuyor)...";

            // Collect ALL protected filenames: current rundown + loaded daily list + TODAY & TOMORROW manifests on NAS!
            var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in _playlist)
            {
                if (!string.IsNullOrWhiteSpace(it.FilePath))
                    protectedSet.Add(Path.GetFileName(it.FilePath));
            }
            foreach (var r in _dailyAllRows)
            {
                if (!string.IsNullOrWhiteSpace(r.TargetFileName))
                    protectedSet.Add(Path.GetFileName(r.TargetFileName));
            }

            // Read today's and tomorrow's playlists off UI thread so upcoming clips are NEVER deleted!
            var nasProtected = await Task.Run(() =>
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    NetworkShareHelper.EnsureShareConnected(
                        _settings.PlaylistShareRoot, _settings.SmbUsername, _settings.GetSmbPassword());
                    foreach (var dt in new[] { DateTime.Today, DateTime.Today.AddDays(1), DateTime.Today.AddDays(2) })
                    {
                        var mf = DailyManifestLoader.LoadFromShare(_settings.PlaylistShareRoot, dt, channel);
                        if (mf.Ok)
                        {
                            foreach (var row in mf.Items)
                            {
                                if (!string.IsNullOrWhiteSpace(row.TargetFileName))
                                    set.Add(Path.GetFileName(row.TargetFileName));
                            }
                        }
                    }
                }
                catch { }
                return set;
            });
            foreach (var fn in nasProtected) protectedSet.Add(fn);

            var protectedList = protectedSet.ToList();

            // Step 1: Safe DRY-RUN analysis (deletes ZERO bytes!)
            var dryResp = await _rpc.CallAsync("clips.cleanup_unused", new
            {
                protected_files = protectedList,
                min_age_hours = 24,
                dry_run = true
            }, timeoutMs: 30000);

            if (!dryResp.Ok)
            {
                string err = dryResp.Error.Contains("Unknown method", StringComparison.OrdinalIgnoreCase)
                    ? "Bu özellik için 206 üzerindeki BroadcastEngineService v1.6.0 sürümüne güncellenmelidir."
                    : dryResp.Error;
                MessageBox.Show("Disk temizlik analizi yapılamadı:\n" + err, "Disk Temizliği", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int scanned = dryResp.Result.TryGetProperty("total_scanned", out var scEl) ? scEl.GetInt32() : 0;
            int protCount = dryResp.Result.TryGetProperty("protected_count", out var prEl) ? prEl.GetInt32() : 0;
            int recentCount = dryResp.Result.TryGetProperty("skipped_recent_count", out var rcEl) ? rcEl.GetInt32() : 0;
            int candCount = dryResp.Result.TryGetProperty("candidate_count", out var ccEl) ? ccEl.GetInt32() : 0;
            double candGb = dryResp.Result.TryGetProperty("candidate_gb", out var gbEl) ? gbEl.GetDouble() : 0.0;
            var samples = new List<string>();
            if (dryResp.Result.TryGetProperty("sample_files", out var sfEl) && sfEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var el in sfEl.EnumerateArray().Take(12))
                    samples.Add(el.GetString() ?? "");
            }

            if (candCount == 0)
            {
                string cleanMsg = $"✓ Silinecek kullanılmayan eski klip bulunamadı.\n\n" +
                                  $"Klasör: {_serverClipsDir} ({ActiveEngineHost}:{ActiveEnginePort})\n" +
                                  $"Taranan toplam klip: {scanned}\n" +
                                  $"Korunan (aktif liste + bugün/yarın + intro/reklam): {protCount}\n" +
                                  $"Son 24 saat içinde eklenen (korunan): {recentCount}";
                BottomStatusLeft.Text = $"✓ Disk temiz: silinecek kullanılmayan eski klip yok ({protCount} korunan).";
                MessageBox.Show(cleanMsg, "Disk Temizliği — Temiz", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string samplePreview = samples.Count > 0
                ? "\n\nSilinecek örnek dosyalar:\n• " + string.Join("\n• ", samples) + (candCount > samples.Count ? $"\n... (+{candCount - samples.Count} dosya daha)" : "")
                : "";

            var confirm = MessageBox.Show(
                $"KONTROLLÜ DİSK TEMİZLİĞİ ÖNİZLEMESİ ({_settings.ChannelName} — {_serverClipsDir})\n\n" +
                $"• Taranan toplam klip: {scanned}\n" +
                $"• KORUNAN (aktif liste + bugün/yarın + intro/jenerik): {protCount}\n" +
                $"• Son 24 saat içinde gelen (KORUNAN): {recentCount}\n" +
                $"• SİLİNECEK kullanılmayan eski klip: {candCount} dosya (~{candGb:F2} GB yer açılacak)" +
                samplePreview +
                "\n\nBu kullanılmayan eski klipler sunucu diskinden kalıcı olarak silinsin mi?",
                "Kontrollü Disk Temizliği Onayı",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes) return;

            // Step 2: Confirmed execution (dry_run = false)
            BottomStatusLeft.Text = $"🧹 {candCount} kullanılmayan eski klip temizleniyor...";
            var execResp = await _rpc.CallAsync("clips.cleanup_unused", new
            {
                protected_files = protectedList,
                min_age_hours = 24,
                dry_run = false
            }, timeoutMs: 60000);

            if (!execResp.Ok)
            {
                MessageBox.Show("Disk temizleme hatası: " + execResp.Error, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            int deleted = execResp.Result.TryGetProperty("deleted_count", out var delEl) ? delEl.GetInt32() : 0;
            int failed = execResp.Result.TryGetProperty("failed_count", out var flEl) ? flEl.GetInt32() : 0;
            double freedGb = execResp.Result.TryGetProperty("freed_gb", out var frEl) ? frEl.GetDouble() : 0.0;

            string doneMsg = $"🧹 Disk temizliği tamamlandı: {deleted} kullanılmayan klip silindi, {freedGb:F2} GB yer açıldı" +
                             (failed > 0 ? $" ({failed} dosya kilitli/atlandı)" : "") + ".";
            BottomStatusLeft.Text = doneMsg;
            _ctrlLog.Info("ClipsCleanup", $"{doneMsg} (Klasör={_serverClipsDir}, Korunan={protCount})");
            await RefreshLocalClipsAsync(false);
            MessageBox.Show(doneMsg, "Disk Temizliği Tamamlandı", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            if (DailyCleanupClipsBtn != null)
            {
                DailyCleanupClipsBtn.IsEnabled = true;
                DailyCleanupClipsBtn.Content = "🧹 Disk Temizle";
            }
        }
    }

    private async Task RefreshTransferLogsAsync()
    {
        if (_transferLogsBusy) return;
        _transferLogsBusy = true;
        try
        {
            var rows = new List<TransferLogRowDto>(160);

            // 1. Live Orchestrator TRANSFER audit logs filtered strictly to THIS controller's channel/engine!
            if (_orch != null && _orch.IsConfigured)
            {
                bool isWay = ControllerSettings.IsWayProfile ||
                             _settings.PlaylistChannelCode.Contains("WAY", StringComparison.OrdinalIgnoreCase);
                string ownDevice = isWay ? "playout-206-way" : "playout-206-master";
                string otherDevice = isWay ? "playout-206-master" : "playout-206-way";
                string otherChannel = isWay ? "Semerkand_HD" : "Semerkand_WAY";

                var auditLogs = await _orch.GetTransferAuditLogsAsync(limit: 160);
                foreach (var a in auditLogs)
                {
                    // Strict HD vs WAY isolation in Transfer Logs
                    if (!string.IsNullOrWhiteSpace(a.TargetDevice))
                    {
                        if (!string.Equals(a.TargetDevice, ownDevice, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    else
                    {
                        if (a.Message.Contains(otherChannel, StringComparison.OrdinalIgnoreCase) ||
                            a.Message.Contains(otherDevice, StringComparison.OrdinalIgnoreCase) ||
                            a.ActorDevice.Contains(isWay ? "mcr-ctrl-dell" : "mcr-ctrl-way", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    string tsLocal = a.CreatedAt;
                    string sortKey = a.CreatedAt;
                    if (DateTimeOffset.TryParse(a.CreatedAt, out var dto))
                    {
                        var loc = dto.ToLocalTime();
                        tsLocal = loc.ToString("yyyy-MM-dd HH:mm:ss");
                        sortKey = loc.ToString("yyyy-MM-dd HH:mm:ss.fff");
                    }

                    string inferredStatus = a.Action switch
                    {
                        "TRANSFER_CANCELLED" => "CANCELLED",
                        "TRANSFER_COMPLETED" or "TRANSFER_ALREADY_EXISTS" => "COMPLETED",
                        "TRANSFER_FAILED" or "TRANSFER_DEAD_LETTER" => "DEAD_LETTER",
                        "TRANSFER_DEFERRED" => "DEFERRED_ON_AIR",
                        _ => a.Severity is "ERROR" or "WARN" ? "DEAD_LETTER" : ""
                    };
                    var classified = TransferErrorCatalog.Classify(inferredStatus, a.Message);
                    string code = a.Action == "TRANSFER_ENQUEUED" ? "QUEUE"
                        : a.Action == "TRANSFER_RETRY" ? "RETRY"
                        : classified.Code;

                    string src = !string.IsNullOrWhiteSpace(a.ServiceNode) ? a.ServiceNode
                        : (!string.IsNullOrWhiteSpace(a.ActorDevice) ? a.ActorDevice : "100.82");
                    if (src.Contains("transfer-202", StringComparison.OrdinalIgnoreCase)) src = "202 Servis";
                    else if (src.Contains("mcr-ctrl", StringComparison.OrdinalIgnoreCase)) src = "Controller";

                    string jobPrefix = a.RefJobId.HasValue ? $"[#{a.RefJobId}] " : "";
                    rows.Add(new TransferLogRowDto
                    {
                        Timestamp = tsLocal,
                        SortKey = sortKey,
                        Source = src,
                        Severity = string.IsNullOrWhiteSpace(a.Severity) ? "INFO" : a.Severity.ToUpperInvariant(),
                        ErrorCode = code,
                        Message = $"{jobPrefix}{a.Message}"
                    });
                }
            }

            // 2. Local Controller Transfer logs
            foreach (var c in _ctrlLog.GetEntries().Where(x =>
                         x.Component.Equals("Transfer", StringComparison.OrdinalIgnoreCase) ||
                         x.Message.Contains("transfer", StringComparison.OrdinalIgnoreCase) ||
                         x.Message.Contains("Aktarım", StringComparison.OrdinalIgnoreCase)))
            {
                string code = "INFO";
                var m = System.Text.RegularExpressions.Regex.Match(c.Message, @"\[(TRF-\d{3}|OK|RUN|RETRY|QUEUE)\]");
                if (m.Success) code = m.Groups[1].Value;
                else if (c.Level is "ERROR" or "WARN") code = TransferErrorCatalog.Classify("DEAD_LETTER", c.Message).Code;

                rows.Add(new TransferLogRowDto
                {
                    Timestamp = c.Timestamp,
                    SortKey = c.Timestamp,
                    Source = "Controller",
                    Severity = c.Level,
                    ErrorCode = code,
                    Message = c.Message
                });
            }

            var ordered = rows
                .OrderByDescending(r => r.SortKey, StringComparer.Ordinal)
                .Take(200)
                .ToList();

            _transferLogRows.Clear();
            foreach (var r in ordered) _transferLogRows.Add(r);
        }
        catch { }
        finally
        {
            _transferLogsBusy = false;
        }
    }

    private void TransferLogsResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double cur = double.IsNaN(TransferLogsGrid.Height) ? 195 : TransferLogsGrid.Height;
        TransferLogsGrid.Height = Math.Clamp(cur + e.VerticalChange, 110, 650);
    }

    private void TransferLogsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            CopyTransferLogsBtn_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void CopyTransferLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = TransferLogsGrid.SelectedItems.OfType<TransferLogRowDto>().ToList();
        var target = sel.Count > 0 ? sel : _transferLogRows.ToList();
        if (target.Count == 0) return;

        var sb = new System.Text.StringBuilder();
        foreach (var r in target)
            sb.AppendLine($"{r.Timestamp}\t[{r.ErrorCode}]\t{r.Source}\t{r.Severity}\t{r.Message}");
        try
        {
            Clipboard.SetText(sb.ToString().TrimEnd());
            TransferActionFeedbackText.Text = $"✓ {target.Count} transfer logu kopyalandı";
        }
        catch { }
    }

    private void ExportTransferLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = TransferLogsGrid.SelectedItems.OfType<TransferLogRowDto>().ToList();
        var target = sel.Count > 1 ? sel : _transferLogRows.ToList();
        if (target.Count == 0)
        {
            MessageBox.Show("Dışa aktarılacak transfer logu bulunamadı.", "Transfer Logları", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Transfer Loglarını Dışa Aktar",
            FileName = $"Semerkand_Transfer_Log_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.csv",
            Filter = "CSV Dosyası (*.csv)|*.csv|Metin Dosyası (*.txt)|*.txt",
            DefaultExt = ".csv"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var utf8Bom = new System.Text.UTF8Encoding(true);
            var sb = new System.Text.StringBuilder();
            if (dlg.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var r in target)
                    sb.AppendLine($"{r.Timestamp}\t[{r.ErrorCode}]\t{r.Source}\t{r.Severity}\t{r.Message}");
            }
            else
            {
                static string Esc(string s) => string.IsNullOrEmpty(s) ? "" : (s.Contains(';') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s);
                sb.AppendLine("Zaman;HataKodu;Kaynak;Seviye;Mesaj");
                foreach (var r in target)
                    sb.AppendLine($"{Esc(r.Timestamp)};{Esc(r.ErrorCode)};{Esc(r.Source)};{Esc(r.Severity)};{Esc(r.Message)}");
            }
            File.WriteAllText(dlg.FileName, sb.ToString(), utf8Bom);
            TransferActionFeedbackText.Text = $"✓ {target.Count} satır dışa aktarıldı";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Log kaydedilemedi:\n{ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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

    private async Task TrackManualTransfersAsync(string broadcastDate, string channelCode, HashSet<long> jobIds, HashSet<string> fileNames)
    {
        if (_orch == null || (jobIds.Count == 0 && fileNames.Count == 0)) return;

        var completedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime deadline = DateTime.UtcNow.AddMinutes(5);

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(2000);
            try
            {
                var allJobs = await _orch.GetTransfersAsync(broadcastDate, channelCode);
                var mine = allJobs.Where(j =>
                    (jobIds.Count > 0 && jobIds.Contains(j.Id)) ||
                    fileNames.Contains(j.TargetFileName)).ToList();

                if (mine.Count == 0) continue;

                // Keep latest job per file
                var latest = mine
                    .GroupBy(j => j.TargetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(x => x.Id).First())
                    .ToList();

                bool anyNewlyDone = false;
                bool anyPending = false;
                var activeTexts = new List<string>();
                var errorTexts = new List<string>();

                foreach (var j in latest)
                {
                    switch (j.Status)
                    {
                        case "COMPLETED":
                        case "ALREADY_EXISTS":
                            if (completedFiles.Add(j.TargetFileName))
                                anyNewlyDone = true;
                            break;
                        case "COPYING":
                            anyPending = true;
                            activeTexts.Add($"{j.TargetFileName} %{j.ProgressPct:F0} ({j.SpeedMbps:F0}MB/s)");
                            break;
                        case "VERIFYING":
                            anyPending = true;
                            activeTexts.Add($"{j.TargetFileName} doğrulanıyor");
                            break;
                        case "QUEUED":
                        case "CLAIMED":
                        case "DEFERRED_ON_AIR":
                            anyPending = true;
                            activeTexts.Add($"{j.TargetFileName} sırada");
                            break;
                        case "DEAD_LETTER":
                        case "FAILED_RETRY":
                            if (j.Status == "FAILED_RETRY") anyPending = true;
                            errorTexts.Add($"{j.TargetFileName}: {TranslateErrorToTurkish(j.LastError)}");
                            break;
                    }
                }

                if (anyNewlyDone && _rpc.IsConnected)
                {
                    await _rpc.CallAsync("playlist.verify_files", timeoutMs: 30000);
                    await RefreshPlaylistAsync(forceRebuild: true);
                    await RefreshTransferMonitorAsync();
                    if (IsToolWindowOpen("PROPERTIES")) PopulateSelectedItemProperties();
                }

                if (activeTexts.Count > 0)
                {
                    BottomStatusLeft.Text = $"🚀 Transfer: {string.Join(" | ", activeTexts.Take(2))}";
                }
                else if (!anyPending)
                {
                    if (errorTexts.Count > 0)
                    {
                        string errMsg = string.Join(" | ", errorTexts.Take(2));
                        BottomStatusLeft.Text = $"⚠ Transfer hatası: {errMsg}";
                        _ctrlLog.Warn("Transfer", $"Manuel transfer tamamlanamadı: {errMsg}");
                    }
                    else if (completedFiles.Count > 0)
                    {
                        BottomStatusLeft.Text = $"✅ Transfer tamamlandı ({completedFiles.Count} klip 206'da HAZIR): {string.Join(", ", completedFiles.Take(2))}";
                        _ctrlLog.Info("Transfer", $"Manuel transfer tamamlandı ve 206'da doğrulandı: {string.Join(", ", completedFiles)}");
                    }
                    return;
                }
            }
            catch { }
        }
    }
}
