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

        // Program Monitor runs at ~8 fps ONLY when user clicks "Yayın Ekranını Aç" (0% overhead when closed!)
        _programMonitorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(125) };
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

    private void ToggleProgramMonitorBtn_Click(object sender, RoutedEventArgs e)
    {
        _programMonitorOpen = !_programMonitorOpen;
        if (_programMonitorOpen)
        {
            ProgramMonitorBody.Visibility = Visibility.Visible;
            HeadphoneBtn.Visibility = Visibility.Visible;
            ToggleProgramMonitorBtn.Content = IsEnglish ? "⏹ Hide Monitor" : "⏹ Ekranı Kapat";
            ToggleProgramMonitorBtn.Background = new SolidColorBrush(Color.FromRgb(153, 27, 27));
            MonitorLiveDot.Background = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            MonitorStatusNote.Text = IsEnglish
                ? "Active — isolated LAN preview (does not affect SDI 1)"
                : "Açık — yayından bağımsız düşük gecikmeli ön izleme";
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
            HeadphoneBtn.Content = "🎧 Ses: KAPALI";
            HeadphoneBtn.Background = (Brush)Application.Current.Resources["BtnBg"];
            HeadphoneBtn.Foreground = (Brush)Application.Current.Resources["TextPrimary"];
        }
        ToggleProgramMonitorBtn.Content = IsEnglish ? "▶ Show Broadcast Monitor" : "▶ Yayın Ekranını Aç";
        ToggleProgramMonitorBtn.Background = new SolidColorBrush(Color.FromRgb(21, 101, 192));
        MonitorLiveDot.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        MonitorStatusNote.Text = IsEnglish
            ? "Closed (click to open zero-impact live broadcast preview)"
            : "Kapalı (Tıklayınca yayını etkilemeyen canlı ön izleme açılır)";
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

            if (resp.Result.TryGetProperty("program_jpeg_b64", out var b64El))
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
        if (ArchiveSearchGrid.SelectedItem is ArchiveMediaItemDto a)
        {
            await LoadExternalClipIntoPlayerAsync(Path.GetFileNameWithoutExtension(a.FileName), a.FullPath, "", 0, -1, 0, autoPlay: true, sourceLabel: "📂 Yayın Arşivi (172.30.6.70)");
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
        _settings.BackupControllerUrl = SetBackupControllerBox.Text.Trim();
        _settings.BackupServiceUrl = SetBackupServiceBox.Text.Trim();
        _settings.Save();
        SetBackupStatusText.Text = $"✓ Yedek sistem adresleri kaydedildi ({_settings.BackupEngineHost}:{_settings.BackupEnginePort}).";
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
                $"Controller bağlantısını YEDEK yayın motoruna ({_settings.BackupEngineHost}:{_settings.BackupEnginePort}) geçirmek istediğinize emin misiniz?",
                "Yedek Yayına Geçiş Onayı", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        _settings.EngineHost = _settings.BackupEngineHost;
        _settings.EnginePort = _settings.BackupEnginePort;
        _settings.Save();
        ApplySettingsToUi();
        await TryConnectAsync();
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

    private async void TransferSelectedPlaylistItems_Click(object sender, RoutedEventArgs e)
    {
        var selected = PlaylistGrid.SelectedItems
            .OfType<PlaylistItemDto>()
            .Where(x => x.Type != "LIVE" && !string.IsNullOrWhiteSpace(x.FilePath))
            .ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show("Transfer etmek için yayın listesinden en az bir klip satırı seçin (CANLI satırları hariç).",
                "Transfer İşlemi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_orch == null || !_orch.IsConfigured)
        {
            MessageBox.Show("Merkez Orchestrator / Transfer API anahtarı (CONTROLLER_API_KEY) ayarlı değil.\nAyarlar panelinden kontrol edin.",
                "Transfer Ayarı Eksik", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var missing = selected.Where(x => x.FileMissing).ToList();
        List<PlaylistItemDto> targets;
        if (missing.Count > 0)
        {
            targets = missing;
        }
        else
        {
            var confirm = MessageBox.Show(
                selected.Count == 1
                    ? $"'{selected[0].NameText}' dosyası 206 yayın sunucusunda zaten mevcut görünüyor.\nYine de 202 servisi üzerinden yeniden transfer edilsin mi?"
                    : $"Seçili {selected.Count} klip 206 yayın sunucusunda zaten mevcut görünüyor.\nYine de yeniden transfer edilsin mi?",
                "Yeniden Transfer Onayı",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            targets = selected;
        }

        BottomStatusLeft.Text = $"🚀 Transfer hazırlanıyor ({targets.Count} klip için kaynak yol çözülüyor)...";
        var rowsToQueue = new List<DailySyncRow>();

        foreach (var it in targets)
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

            // If we still don't have MAM ID or source hint, resolve from 172.30.6.70 Archive / Libero MAM DB
            if (!mamId.HasValue && string.IsNullOrWhiteSpace(sourceHint))
            {
                var (resolvedPath, _) = await ResolvePreviewFromArchiveOrMamAsync(fn, it.NameText, null, null, manifestRow: manifestRow);
                if (!string.IsNullOrWhiteSpace(resolvedPath))
                    sourceHint = resolvedPath;
            }

            string airTime = !string.IsNullOrWhiteSpace(it.StartTimeText) && it.StartTimeText.Contains(':')
                ? it.StartTimeText.Trim()
                : "00:00:01";

            rowsToQueue.Add(new DailySyncRow
            {
                LplFileId = lplId,
                TargetFileName = fn,
                Title = it.NameText,
                StartTime = airTime,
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

        string bDate = _currentManifest?.BroadcastDate ?? DateTime.Today.ToString("yyyy-MM-dd");
        string channel = _currentManifest?.ChannelCode ?? _settings.PlaylistChannelCode;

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

        if (IsToolWindowOpen("DAILYSYNC"))
            _ = RefreshDailyTransferStatusesAsync();

        var trackedNames = rows.Select(r => r.TargetFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var trackedIds = jobs.Select(j => j.Id).ToHashSet();
        _ = TrackManualTransfersAsync(bDate, channel, trackedIds, trackedNames);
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
                    await _rpc.CallAsync("playlist.verify_files");
                    await RefreshPlaylistAsync();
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
