using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BroadcastRejiUI.Services;

namespace BroadcastRejiUI;

public sealed class RejiCueItem : INotifyPropertyChanged
{
    public int Index { get; set; }
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long InFrame { get; set; }
    public long OutFrame { get; set; } = -1;
    public long DurationFrames { get; set; }
    public string DurationTc { get; set; } = "00:00:00:00";
    public string State { get; set; } = "READY";
    public string HoldState { get; set; } = "";
    public bool Loop { get; set; }

    private string _startMode = "auto";
    public string StartMode
    {
        get => _startMode;
        set { _startMode = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StartMode))); }
    }

    private string _endMode = "next";
    public string EndMode
    {
        get => _endMode;
        set { _endMode = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EndMode))); }
    }

    public string TrimDisplay =>
        (InFrame > 0 || (OutFrame > 0 && DurationFrames > 0 && OutFrame > InFrame))
            ? (InFrame == 0 ? "Tam" : $"{TrimDialog.FramesToTc(InFrame)}–{TrimDialog.FramesToTc(OutFrame)}")
            : "Tam";

    public string StatusBadge => State switch
    {
        "ON_AIR" when HoldState == "HOLD_FIRST" => "⏸ İLK KARE",
        "ON_AIR" when HoldState == "HOLD_LAST" => "⏹ SON KARE",
        "ON_AIR" => "▶ YAYINDA",
        "CUED" => "🎯 SIRADA",
        "DONE" => "✓ BİTTİ",
        "ERROR" => "⚠ HATA",
        _ => "● HAZIR"
    };

    public Brush StatusBrush => State switch
    {
        "ON_AIR" when HoldState == "HOLD_FIRST" => new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
        "ON_AIR" when HoldState == "HOLD_LAST" => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        "ON_AIR" => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        "CUED" => new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)),
        "ERROR" => new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
        _ => new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
    };

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    private readonly RejiRpcClient _rpc = new();
    private readonly RejiArchiveSearchService _archiveSearch = new();
    private readonly RejiSettings _settings;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _previewTimer;

    private readonly ObservableCollection<RejiCueItem> _cues = new();
    private readonly List<SearchResultItem> _localMedia = new();
    private readonly ObservableCollection<SearchResultItem> _filteredMedia = new();
    private readonly ObservableCollection<string> _savedPrograms = new();

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _fetchCts;
    private string _engineClipsDir = @"D:\Clips4";

    private bool _pollingStatus;
    private bool _pollingPreview;
    private bool _suppressRowCombo;
    private string _activeItemId = "";
    private bool _activeItemLoop;
    private string _currentTransport = "STOPPED";
    private string _currentHoldState = "";
    private ulong _lastPreviewSeq;

    public MainWindow()
    {
        InitializeComponent();
        _settings = RejiSettings.Load();

        CueGrid.ItemsSource = _cues;
        MediaListBox.ItemsSource = _filteredMedia;
        ProgramsListBox.ItemsSource = _savedPrograms;

        HostBox.Text = _settings.EngineHost;
        PortBox.Text = _settings.EnginePort.ToString();
        PreviewToggleCheck.IsChecked = _settings.PreviewEnabled;
        SelectComboByTag(DefaultStartCombo, _settings.DefaultStartMode);
        SelectComboByTag(DefaultEndCombo, _settings.DefaultEndMode);
        ApplyTheme(_settings.IsDarkTheme);
        RefreshSavedProgramsList();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _statusTimer.Tick += async (_, _) => await PollStatusTickAsync();

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _previewTimer.Tick += async (_, _) => await PollPreviewTickAsync();

        Loaded += async (_, _) =>
        {
            await ConnectAndInitAsync();
            _statusTimer.Start();
            _previewTimer.Start();
        };

        Closing += (_, _) =>
        {
            _statusTimer.Stop();
            _previewTimer.Stop();
            _rpc.Dispose();
        };
    }

    private void ApplyTheme(bool dark)
    {
        _settings.IsDarkTheme = dark;
        var res = Application.Current.Resources;
        if (dark)
        {
            res["AppBgBrush"] = new SolidColorBrush(Color.FromRgb(0x0B, 0x11, 0x20));
            res["SurfaceBrush"] = new SolidColorBrush(Color.FromRgb(0x15, 0x1E, 0x32));
            res["SurfaceAltBrush"] = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));
            res["BorderBrush"] = new SolidColorBrush(Color.FromRgb(0x2A, 0x39, 0x54));
            res["TextPrimaryBrush"] = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            res["TextMutedBrush"] = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            res["InputBgBrush"] = new SolidColorBrush(Color.FromRgb(0x09, 0x0E, 0x1A));
        }
        else
        {
            res["AppBgBrush"] = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            res["SurfaceBrush"] = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
            res["SurfaceAltBrush"] = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
            res["BorderBrush"] = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
            res["TextPrimaryBrush"] = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            res["TextMutedBrush"] = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
            res["InputBgBrush"] = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        }
    }

    private async Task ConnectAndInitAsync()
    {
        string host = HostBox.Text.Trim();
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port < 1 || port > 65535)
        {
            SetFooter("Geçersiz port!");
            return;
        }

        _settings.EngineHost = host;
        _settings.EnginePort = port;
        _settings.Save();

        SetFooter($"Reji Engine'e bağlanılıyor: {host}:{port}...");
        bool ok = await _rpc.ConnectAsync(host, port, 2000);
        if (!ok)
        {
            UpdateTally(false, "ÇEVRİMDIŞI", "");
            SetFooter($"Reji Engine erişilemiyor ({host}:{port}).");
            return;
        }

        await _rpc.CallAsync("system.hello", new { client_name = $"BroadcastRejiUI ({Environment.MachineName})" });
        UpdateTally(true, "BAĞLI", "");
        SetFooter($"Bağlandı: {host}:{port}");
        await RefreshMediaLibraryAsync();
        await RefreshPlaylistAsync();
    }

    private async Task PollStatusTickAsync()
    {
        if (_pollingStatus) return;
        _pollingStatus = true;
        try
        {
            if (!_rpc.IsConnected)
            {
                if (await _rpc.ConnectAsync(_settings.EngineHost, _settings.EnginePort, 1000))
                {
                    await _rpc.CallAsync("system.hello", new { client_name = $"BroadcastRejiUI ({Environment.MachineName})" });
                    await RefreshMediaLibraryAsync();
                }
                else
                {
                    UpdateTally(false, "ÇEVRİMDIŞI", "");
                    return;
                }
            }

            var resp = await _rpc.CallAsync("system.get_status");
            if (!resp.Ok)
            {
                UpdateTally(false, "BAĞLANTI KOPTU", "");
                return;
            }

            var r = resp.Result;
            _currentTransport = GetStr(r, "transport_state", "STOPPED");
            _currentHoldState = GetStr(r, "hold_state", "");
            string activeId = GetStr(r, "active_item_id", "");
            string activeTitle = GetStr(r, "active_item_title", "");
            string clipsDir = GetStr(r, "clips_directory", @"D:\Clips4");
            _engineClipsDir = clipsDir;
            long curF = GetLong(r, "clip_current_frame");
            long totF = GetLong(r, "clip_total_frames");
            long remF = GetLong(r, "clip_remaining_frames");

            SubtitleText.Text = $"Stüdyo VTR Kontrol ({_settings.EngineHost}:{_settings.EnginePort} — {clipsDir})";

            UpdateTally(true, _currentTransport, _currentHoldState);
            ActiveClipTitleText.Text = string.IsNullOrWhiteSpace(activeTitle) ? "Aktif klip yok" : activeTitle;
            TcElapsedText.Text = TrimDialog.FramesToTc(curF);
            TcRemainText.Text = TrimDialog.FramesToTc(remF);
            TcTotalText.Text = TrimDialog.FramesToTc(totF);
            TcRemainText.Foreground = (remF > 0 && remF <= 250 && _currentTransport == "PLAYING")
                ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
                : new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            ClipProgressBar.Value = totF > 0 ? Math.Clamp(100.0 * curF / totF, 0, 100) : 0;

            bool needListRefresh = activeId != _activeItemId || _cues.Count == 0;
            _activeItemId = activeId;

            if (needListRefresh || (DateTime.UtcNow.Millisecond < 360))
            {
                await RefreshPlaylistAsync();
            }

            var activeRow = _cues.FirstOrDefault(x => x.Id == _activeItemId);
            if (activeRow != null)
            {
                _activeItemLoop = activeRow.Loop || activeRow.EndMode == "loop";
                string sm = activeRow.StartMode == "hold_first" ? "İlk Kare Dur" : "Oto Başlat";
                string em = activeRow.EndMode switch
                {
                    "hold_last" => "Son Kare Dur",
                    "loop" => "Döngü (Loop)",
                    "stop" => "Dur (Siyah)",
                    _ => "Sonrakine Geç"
                };
                ActiveClipModeText.Text = $"Başlangıç: {sm}  |  Bitiş: {em}";
                UpdateLoopButton(_activeItemLoop);
            }
            else
            {
                ActiveClipModeText.Text = "Başlangıç: -  |  Bitiş: -";
                UpdateLoopButton(false);
            }
        }
        finally
        {
            _pollingStatus = false;
        }
    }

    private async Task PollPreviewTickAsync()
    {
        if (_pollingPreview || !_rpc.IsConnected || PreviewToggleCheck.IsChecked != true) return;
        _pollingPreview = true;
        try
        {
            var resp = await _rpc.CallAsync("preview.get_frame", null, default, 1200);
            if (!resp.Ok) return;

            ulong seq = (ulong)GetLong(resp.Result, "seq");
            if (seq == _lastPreviewSeq) return;
            _lastPreviewSeq = seq;

            string b64 = GetStr(resp.Result, "program_jpeg", "");
            if (string.IsNullOrEmpty(b64)) return;

            byte[] jpg = Convert.FromBase64String(b64);
            using var ms = new MemoryStream(jpg);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            PreviewImage.Source = bmp;
        }
        catch { }
        finally
        {
            _pollingPreview = false;
        }
    }

    private async Task RefreshPlaylistAsync()
    {
        if (!_rpc.IsConnected) return;
        var resp = await _rpc.CallAsync("playlist.get");
        if (!resp.Ok || !resp.Result.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        string? selectedId = (CueGrid.SelectedItem as RejiCueItem)?.Id;
        _suppressRowCombo = true;
        try
        {
            _cues.Clear();
            int idx = 1;
            foreach (var it in arr.EnumerateArray())
            {
                string id = GetStr(it, "id");
                string st = GetStr(it, "state", "READY");
                var row = new RejiCueItem
                {
                    Index = idx++,
                    Id = id,
                    Title = GetStr(it, "title"),
                    FilePath = GetStr(it, "file_path"),
                    InFrame = GetLong(it, "in_frame"),
                    OutFrame = GetLong(it, "out_frame", -1),
                    DurationFrames = GetLong(it, "duration_frames"),
                    DurationTc = GetStr(it, "duration_tc", "00:00:00:00"),
                    State = st,
                    HoldState = (id == _activeItemId) ? _currentHoldState : "",
                    Loop = GetBool(it, "loop"),
                    StartMode = GetStr(it, "start_mode", "auto"),
                    EndMode = GetStr(it, "end_mode", GetBool(it, "loop") ? "loop" : "next")
                };
                _cues.Add(row);
            }
            if (selectedId != null)
            {
                CueGrid.SelectedItem = _cues.FirstOrDefault(x => x.Id == selectedId);
            }
        }
        finally
        {
            _suppressRowCombo = false;
        }
    }

    private async Task RefreshMediaLibraryAsync()
    {
        if (!_rpc.IsConnected) return;
        var resp = await _rpc.CallAsync("media.list");
        if (!resp.Ok || !resp.Result.TryGetProperty("clips", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        _localMedia.Clear();
        foreach (var c in arr.EnumerateArray())
        {
            long dur = GetLong(c, "duration_frames");
            string fn = GetStr(c, "file_name");
            _localMedia.Add(new SearchResultItem
            {
                FileName = fn,
                DisplayTitle = Path.GetFileNameWithoutExtension(fn),
                FullPath = GetStr(c, "file_path"),
                SourceKind = "LOCAL",
                SourceBadge = "🎬 Reji",
                DurationFrames = dur,
                DurationTc = TrimDialog.FramesToTc(dur)
            });
        }
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            _filteredMedia.Clear();
            foreach (var m in _localMedia) _filteredMedia.Add(m);
        }
    }

    private async Task ExecuteSearchAsync()
    {
        if (MediaListBox == null || SearchBox == null || SearchScopeCombo == null) return;
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        string q = (SearchBox.Text ?? "").Trim();
        string scope = GetComboTag(SearchScopeCombo, "ALL");

        if (string.IsNullOrWhiteSpace(q))
        {
            _filteredMedia.Clear();
            if (scope is "ALL" or "LOCAL")
            {
                foreach (var m in _localMedia) _filteredMedia.Add(m);
            }
            return;
        }

        BtnSearchAll.IsEnabled = false;
        SetFooter($"Aranıyor ({scope}): '{q}' (Reji + MAM + Yayın Arşivi)...");
        try
        {
            var results = await _archiveSearch.SearchAllAsync(q, scope, _localMedia, _settings, ct);
            if (ct.IsCancellationRequested) return;
            _filteredMedia.Clear();
            foreach (var r in results) _filteredMedia.Add(r);
            SetFooter($"Arama tamamlandı: {results.Count} klip bulundu ('{q}').");
        }
        catch (OperationCanceledException) { }
        finally
        {
            BtnSearchAll.IsEnabled = true;
        }
    }

    private void UpdateTally(bool connected, string transport, string holdState)
    {
        if (!connected)
        {
            TallyBadgeText.Text = transport;
            TallyBadge.Background = new SolidColorBrush(Color.FromRgb(0x99, 0x1B, 0x1B));
            TallyDot.Fill = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            PreviewOverlayText.Text = "BAĞLANTI YOK";
            return;
        }

        if (transport == "PLAYING")
        {
            TallyBadgeText.Text = _activeItemLoop ? "▶ YAYINDA (LOOP)" : "▶ YAYINDA";
            TallyBadge.Background = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            TallyDot.Fill = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            PreviewOverlayText.Text = _activeItemLoop ? "ON-AIR • LOOP" : "ON-AIR";
            PreviewOverlayBadge.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x15, 0x80, 0x3D));
        }
        else if (transport == "PAUSED" && holdState == "HOLD_FIRST")
        {
            TallyBadgeText.Text = "⏸ İLK KAREDE BEKLİYOR";
            TallyBadge.Background = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
            TallyDot.Fill = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
            PreviewOverlayText.Text = "HOLD FIRST (PLAY BEKLİYOR)";
            PreviewOverlayBadge.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x02, 0x84, 0xC7));
        }
        else if (transport == "PAUSED" && holdState == "HOLD_LAST")
        {
            TallyBadgeText.Text = "⏹ SON KAREDE DURDU";
            TallyBadge.Background = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
            TallyDot.Fill = new SolidColorBrush(Color.FromRgb(0xFD, 0xE0, 0x47));
            PreviewOverlayText.Text = "HOLD LAST (SON KARE)";
            PreviewOverlayBadge.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0xB4, 0x53, 0x09));
        }
        else if (transport == "PAUSED")
        {
            TallyBadgeText.Text = "⏸ DONUK (PAUSE)";
            TallyBadge.Background = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
            TallyDot.Fill = new SolidColorBrush(Color.FromRgb(0xFD, 0xE0, 0x47));
            PreviewOverlayText.Text = "FREEZE / PAUSE";
            PreviewOverlayBadge.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0xB4, 0x53, 0x09));
        }
        else
        {
            TallyBadgeText.Text = "● HAZIR / DURDU";
            TallyBadge.Background = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            TallyDot.Fill = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            PreviewOverlayText.Text = "STANDBY";
            PreviewOverlayBadge.Background = new SolidColorBrush(Color.FromArgb(0xAA, 0x1E, 0x29, 0x3B));
        }
    }

    private void UpdateLoopButton(bool active)
    {
        BtnLoopToggle.Content = active ? "🔁 LOOP: AÇIK" : "🔁 LOOP: KAPALI";
        BtnLoopToggle.Background = new SolidColorBrush(active
            ? Color.FromRgb(0x7C, 0x3A, 0xED)
            : Color.FromRgb(0x47, 0x55, 0x69));
    }

    // ===== TRANSPORT & CUE ACTIONS =====

    private async void BtnPlayTake_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        if (_currentTransport == "STOPPED" && CueGrid.SelectedItem is RejiCueItem sel)
        {
            await _rpc.CallAsync("transport.jump", new { item_id = sel.Id });
        }
        else
        {
            await _rpc.CallAsync("transport.play");
        }
        await RefreshPlaylistAsync();
    }

    private async void BtnFreeze_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        await _rpc.CallAsync("transport.pause");
    }

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        await _rpc.CallAsync("transport.stop");
        await RefreshPlaylistAsync();
    }

    private async void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        await _rpc.CallAsync("transport.next");
        await RefreshPlaylistAsync();
    }

    private async void BtnLoopToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var target = _cues.FirstOrDefault(x => x.Id == _activeItemId) ?? (CueGrid.SelectedItem as RejiCueItem);
        if (target == null) return;
        bool nextLoop = !(target.Loop || target.EndMode == "loop");
        string nextEnd = nextLoop ? "loop" : "hold_last";
        await _rpc.CallAsync("playlist.update_item", new { item_id = target.Id, loop = nextLoop, end_mode = nextEnd });
        SetFooter($"{target.Title}: Loop {(nextLoop ? "AÇILDI" : "KAPATILDI")}.");
        await RefreshPlaylistAsync();
    }

    private async void BtnCueSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var row = (CueGrid.SelectedItem as RejiCueItem) ?? _cues.FirstOrDefault(x => x.Id == _activeItemId) ?? _cues.FirstOrDefault();
        if (row == null) return;
        var resp = await _rpc.CallAsync("transport.cue_hold_first", new { item_id = row.Id });
        SetFooter(resp.Ok ? $"İlk kareye alındı (HOLD FIRST): {row.Title}" : $"CUE hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void BtnTakeSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        var resp = await _rpc.CallAsync("transport.jump", new { item_id = row.Id });
        SetFooter(resp.Ok ? $"Yayına verildi (TAKE): {row.Title}" : $"TAKE hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void CueGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        if (row.StartMode == "hold_first")
        {
            await _rpc.CallAsync("transport.cue_hold_first", new { item_id = row.Id });
            SetFooter($"İlk kareye alındı (PLAY bekliyor): {row.Title}");
        }
        else
        {
            await _rpc.CallAsync("transport.jump", new { item_id = row.Id });
            SetFooter($"Yayına verildi: {row.Title}");
        }
        await RefreshPlaylistAsync();
    }

    private async void RowModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRowCombo || !_rpc.IsConnected) return;
        if (sender is not ComboBox cb || cb.DataContext is not RejiCueItem row) return;
        await _rpc.CallAsync("playlist.update_item", new
        {
            item_id = row.Id,
            start_mode = row.StartMode,
            end_mode = row.EndMode,
            loop = row.EndMode == "loop"
        });
        SetFooter($"Mod güncellendi ({row.Title}): Başlangıç={row.StartMode}, Bitiş={row.EndMode}");
    }

    private async void BtnMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        int idx = _cues.IndexOf(row);
        if (idx <= 0) return;
        await _rpc.CallAsync("playlist.move", new { item_id = row.Id, to_index = idx - 1 });
        await RefreshPlaylistAsync();
    }

    private async void BtnMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        int idx = _cues.IndexOf(row);
        if (idx < 0 || idx >= _cues.Count - 1) return;
        await _rpc.CallAsync("playlist.move", new { item_id = row.Id, to_index = idx + 1 });
        await RefreshPlaylistAsync();
    }

    private async void BtnTrimSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        long total = Math.Max(row.OutFrame, row.InFrame + row.DurationFrames);
        if (total <= 0) total = 25 * 60;
        var dlg = new TrimDialog(row.Title, total, row.InFrame, row.OutFrame) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var resp = await _rpc.CallAsync("playlist.update_item", new
        {
            item_id = row.Id,
            in_frame = dlg.ResultInFrame,
            out_frame = dlg.ResultOutFrame
        });
        SetFooter(resp.Ok ? $"Trim kaydedildi: {row.Title}" : $"Trim hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void BtnDeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        var resp = await _rpc.CallAsync("playlist.remove", new { item_id = row.Id });
        SetFooter(resp.Ok ? $"Silindi: {row.Title}" : $"Silinemedi: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void BtnClearList_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        if (MessageBox.Show("Reji listesi temizlensin mi?", "Listeyi Temizle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await _rpc.CallAsync("playlist.clear");
        await RefreshPlaylistAsync();
        SetFooter("Reji listesi temizlendi.");
    }

    // ===== MEDIA SEARCH & AUTO-FETCH ("BUL VE GETİR") =====

    private async void BtnAddSelectedMedia_Click(object sender, RoutedEventArgs e) => await AddSelectedMediaAsync();
    private async void MediaListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await AddSelectedMediaAsync();

    private async Task AddSelectedMediaAsync()
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Önce Reji Engine'e bağlanın.", "Bağlantı Yok", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MediaListBox.SelectedItem is not SearchResultItem m) return;

        string targetPath = m.FullPath;

        // If the clip is in MAM or Yayın Arşivi (not yet in D:\Clips4), automatically fetch it to D:\Clips4!
        if (!m.IsLocalReady)
        {
            var existingLocal = _localMedia.FirstOrDefault(x =>
                string.Equals(x.FileName, m.FileName, StringComparison.OrdinalIgnoreCase));

            if (existingLocal != null)
            {
                targetPath = existingLocal.FullPath;
            }
            else
            {
                _fetchCts?.Cancel();
                _fetchCts = new CancellationTokenSource();
                FetchProgressPanel.Visibility = Visibility.Visible;
                FetchProgressBar.Value = 0;
                FetchStatusText.Text = $"{m.FileName} kaynağından aranıyor...";
                BtnAddMedia.IsEnabled = false;

                var prog = new Progress<(int Percent, double SpeedMBps, string Status)>(p =>
                {
                    FetchProgressBar.Value = p.Percent;
                    FetchStatusText.Text = p.Status;
                });

                var fetchRes = _settings.UseTransferService202
                    ? await RejiArchiveSearchService.FetchVia202TransferServiceAsync(
                        m, _engineClipsDir, _settings, prog, _fetchCts.Token)
                    : await RejiArchiveSearchService.FetchToRejiClipsAsync(
                        m, _engineClipsDir, _settings, prog, _fetchCts.Token);

                FetchProgressPanel.Visibility = Visibility.Collapsed;
                BtnAddMedia.IsEnabled = true;

                if (!fetchRes.Ok)
                {
                    MessageBox.Show(fetchRes.Error, "Dosya Getirilemedi", MessageBoxButton.OK, MessageBoxImage.Warning);
                    SetFooter(fetchRes.Error);
                    return;
                }

                targetPath = fetchRes.EngineLocalPath;
                await RefreshMediaLibraryAsync();
            }
        }

        string sm = GetComboTag(DefaultStartCombo, "hold_first");
        string em = GetComboTag(DefaultEndCombo, "hold_last");
        var resp = await _rpc.CallAsync("playlist.add_clip", new
        {
            path = targetPath,
            title = string.IsNullOrWhiteSpace(m.DisplayTitle) ? Path.GetFileNameWithoutExtension(m.FileName) : m.DisplayTitle,
            start_mode = sm,
            end_mode = em,
            loop = em == "loop"
        });
        SetFooter(resp.Ok ? $"Listeye eklendi: {m.FileName}" : $"Ekleme hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private void BtnCancelFetch_Click(object sender, RoutedEventArgs e)
    {
        _fetchCts?.Cancel();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Fast local instant filter while typing; press Enter or 'Ara' for full MAM + Yayın Arşivi search
        if (SearchScopeCombo == null || MediaListBox == null) return;
        string scope = GetComboTag(SearchScopeCombo, "ALL");
        string q = (SearchBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(q) || scope == "LOCAL")
        {
            _filteredMedia.Clear();
            foreach (var m in _localMedia)
            {
                if (string.IsNullOrEmpty(q) || m.FileName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    _filteredMedia.Add(m);
            }
        }
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ExecuteSearchAsync();
        }
    }

    private async void BtnSearchAll_Click(object sender, RoutedEventArgs e) => await ExecuteSearchAsync();
    private async void SearchScope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        await ExecuteSearchAsync();
    }
    private async void BtnRefreshMedia_Click(object sender, RoutedEventArgs e) => await RefreshMediaLibraryAsync();

    private void DefaultMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_settings == null) return;
        _settings.DefaultStartMode = GetComboTag(DefaultStartCombo, "hold_first");
        _settings.DefaultEndMode = GetComboTag(DefaultEndCombo, "hold_last");
        _settings.Save();
    }

    // ===== SAVED REJI PROGRAMS (Program Bazlı Kaydet / Yükle / Sil) =====

    private void RefreshSavedProgramsList()
    {
        _savedPrograms.Clear();
        try
        {
            string dir = _settings.ResolvedProgramsDir;
            foreach (string f in Directory.GetFiles(dir, "*.reji.json").OrderBy(x => x))
            {
                string name = Path.GetFileName(f);
                if (name.EndsWith(".reji.json", StringComparison.OrdinalIgnoreCase))
                    name = name[..^10];
                _savedPrograms.Add(name);
            }
        }
        catch { }
    }

    private void BtnSaveProgram_Click(object sender, RoutedEventArgs e)
    {
        string name = (ProgramNameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("Lütfen bir program adı girin (örn: Sabah Haberleri).", "Program Adı Gerekli", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_cues.Count == 0)
        {
            MessageBox.Show("Kaydedilecek klip listesi boş.", "Liste Boş", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string safe = string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var prog = new SavedRejiProgram
        {
            ProgramName = name,
            SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Items = _cues.Select(c => new SavedRejiCue
            {
                Title = c.Title,
                FilePath = c.FilePath,
                InFrame = c.InFrame,
                OutFrame = c.OutFrame,
                DurationFrames = c.DurationFrames,
                StartMode = c.StartMode,
                EndMode = c.EndMode
            }).ToList()
        };

        string path = Path.Combine(_settings.ResolvedProgramsDir, safe + ".reji.json");
        File.WriteAllText(path, JsonSerializer.Serialize(prog, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        RefreshSavedProgramsList();
        SetFooter($"Program kaydedildi: {name} ({prog.Items.Count} klip, Start/Stop/Loop/Trim dahil).");
    }

    private async void BtnLoadProgram_Click(object sender, RoutedEventArgs e) => await LoadSelectedProgramAsync();
    private async void ProgramsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await LoadSelectedProgramAsync();

    private async Task LoadSelectedProgramAsync()
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Önce Reji Engine'e bağlanın.", "Bağlantı Yok", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (ProgramsListBox.SelectedItem is not string progName) return;

        string path = Path.Combine(_settings.ResolvedProgramsDir, progName + ".reji.json");
        if (!File.Exists(path)) return;

        var prog = JsonSerializer.Deserialize<SavedRejiProgram>(File.ReadAllText(path, Encoding.UTF8));
        if (prog == null || prog.Items.Count == 0) return;

        var ask = MessageBox.Show(
            $"'{prog.ProgramName}' ({prog.Items.Count} klip) yüklensin mi?\n\nEvet = Mevcut listeyi temizleyip bunu yükle\nHayır = Mevcut listenin altına ekle",
            "Programı Yükle", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (ask == MessageBoxResult.Cancel) return;

        if (ask == MessageBoxResult.Yes)
        {
            await _rpc.CallAsync("playlist.clear");
        }

        var batchItems = prog.Items.Select(x => new
        {
            is_live = false,
            path = x.FilePath,
            title = x.Title,
            in_frame = x.InFrame,
            out_frame = x.OutFrame,
            loop = x.EndMode == "loop",
            start_mode = x.StartMode,
            end_mode = x.EndMode,
            allow_missing = true,
            expected_duration_frames = x.DurationFrames
        }).ToList();

        var resp = await _rpc.CallAsync("playlist.add_batch", new { items = batchItems }, timeoutMs: 15000);
        ProgramNameBox.Text = prog.ProgramName;
        SetFooter(resp.Ok ? $"Program yüklendi: {prog.ProgramName} ({prog.Items.Count} klip)" : $"Yükleme hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private void BtnDeleteProgram_Click(object sender, RoutedEventArgs e)
    {
        if (ProgramsListBox.SelectedItem is not string progName) return;
        if (MessageBox.Show($"'{progName}' kayıtlı programı silinsin mi?", "Programı Sil", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        string path = Path.Combine(_settings.ResolvedProgramsDir, progName + ".reji.json");
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        RefreshSavedProgramsList();
        SetFooter($"Program silindi: {progName}");
    }

    // ===== OTHER EVENTS =====

    private async void BtnConnect_Click(object sender, RoutedEventArgs e) => await ConnectAndInitAsync();
    private async void ConnectBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await ConnectAndInitAsync(); }
    }

    private void BtnEngineConfig_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new EngineConfigDialog(_rpc, _settings) { Owner = this };
        dlg.ShowDialog();
    }

    private void PreviewToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        _settings.PreviewEnabled = PreviewToggleCheck.IsChecked == true;
        _settings.Save();
        if (!_settings.PreviewEnabled) PreviewImage.Source = null;
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_settings.IsDarkTheme);
        _settings.Save();
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await RefreshMediaLibraryAsync();
            await RefreshPlaylistAsync();
            SetFooter("Liste ve medya klasörü yenilendi (F5).");
            return;
        }
        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox)
        {
            e.Handled = true;
            BtnPlayTake_Click(sender, e);
        }
    }

    private void SetFooter(string msg) => FooterText.Text = $"{DateTime.Now:HH:mm:ss} — {msg}";

    private static string GetComboTag(ComboBox cb, string def) =>
        (cb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? def;

    private static void SelectComboByTag(ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
    }

    private static string GetStr(JsonElement e, string k, string def = "") =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? def) : def;
    private static long GetLong(JsonElement e, string k, long def = 0) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.TryGetInt64(out long val) ? val : def;
    private static bool GetBool(JsonElement e, string k, bool def = false) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;
}
