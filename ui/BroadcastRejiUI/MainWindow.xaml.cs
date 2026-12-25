using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BroadcastRejiUI.Services;

namespace BroadcastRejiUI;

public sealed class RejiTransferRow
{
    public long JobId { get; set; }
    public string Status { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ProgressText { get; set; } = "";
    public string SpeedText { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
}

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
    private string _state = "READY";
    public string State
    {
        get => _state;
        set { if (_state == value) return; _state = value; OnPropertyChanged(nameof(State)); OnPropertyChanged(nameof(StatusBadge)); OnPropertyChanged(nameof(StatusBrush)); }
    }

    private string _holdState = "";
    public string HoldState
    {
        get => _holdState;
        set { if (_holdState == value) return; _holdState = value; OnPropertyChanged(nameof(HoldState)); OnPropertyChanged(nameof(StatusBadge)); OnPropertyChanged(nameof(StatusBrush)); }
    }

    private string _errorMessage = "";
    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (_errorMessage == value) return; _errorMessage = value; OnPropertyChanged(nameof(ErrorMessage)); OnPropertyChanged(nameof(StatusTooltip)); }
    }

    public bool FileMissing { get; set; }

    public string StatusTooltip =>
        !string.IsNullOrWhiteSpace(ErrorMessage)
            ? $"HATA: {ErrorMessage}"
            : (FileMissing ? $"Dosya henüz 206 D:\\Clips4 içinde yok ({FilePath})" : StatusBadge);

    public bool Loop { get; set; }

    private string _groupName = "Genel";
    public string GroupName
    {
        get => _groupName;
        set { if (_groupName == value) return; _groupName = value; OnPropertyChanged(nameof(GroupName)); }
    }

    private string _startMode = "none"; // "none" | "hold_first" | "start"
    public string StartMode
    {
        get => _startMode;
        set
        {
            _startMode = value;
            OnPropertyChanged(nameof(StartMode));
            OnPropertyChanged(nameof(StartSvgData));
            OnPropertyChanged(nameof(StartHasIcon));
            OnPropertyChanged(nameof(StartIconLabel));
            OnPropertyChanged(nameof(StartIconBg));
            OnPropertyChanged(nameof(StartIconBorder));
            OnPropertyChanged(nameof(StartIconFg));
            OnPropertyChanged(nameof(StartIconTooltip));
        }
    }

    private string _endMode = "none"; // "none" | "hold_last" | "loop" | "start" | "stop"
    public string EndMode
    {
        get => _endMode;
        set
        {
            _endMode = value;
            OnPropertyChanged(nameof(EndMode));
            OnPropertyChanged(nameof(EndSvgData));
            OnPropertyChanged(nameof(EndHasIcon));
            OnPropertyChanged(nameof(EndIconLabel));
            OnPropertyChanged(nameof(EndIconBg));
            OnPropertyChanged(nameof(EndIconBorder));
            OnPropertyChanged(nameof(EndIconFg));
            OnPropertyChanged(nameof(EndIconTooltip));
        }
    }

    // Crisp vector SVG paths (never invisible / never broken emoji boxes!)
    private static readonly Geometry GeoStop  = Geometry.Parse("M 3,3 H 13 V 13 H 3 Z");
    private static readonly Geometry GeoPlay  = Geometry.Parse("M 4,2 L 14,8 L 4,14 Z");
    private static readonly Geometry GeoLoop  = Geometry.Parse("M 12,4 H 5 C 3.3,4 2,5.3 2,7 V 9 H 4 V 7 C 4,6.4 4.4,6 5,6 H 12 V 8.5 L 15.5,5 L 12,1.5 V 4 Z M 4,12 H 11 C 12.7,12 14,10.7 14,9 V 7 H 12 V 9 C 12,9.6 11.6,10 11,10 H 4 V 7.5 L 0.5,11 L 4,14.5 V 12 Z");
    private static readonly Geometry GeoBlack = Geometry.Parse("M 2,3 H 14 V 13 H 2 Z M 4,5 V 11 H 12 V 5 Z");

    public Geometry? StartSvgData => StartMode switch
    {
        "hold_first" => GeoStop,
        "start" => GeoPlay,
        _ => null
    };

    public Visibility StartHasIcon => StartMode == "none" ? Visibility.Collapsed : Visibility.Visible;

    public string StartIconLabel => StartMode switch
    {
        "hold_first" => "STOP",
        "start" => "START",
        _ => ""
    };

    public Brush StartIconBg => StartMode switch
    {
        "hold_first" => new SolidColorBrush(Color.FromArgb(0x45, 0xEF, 0x44, 0x44)),
        "start" => new SolidColorBrush(Color.FromArgb(0x45, 0x22, 0xC5, 0x5E)),
        _ => Brushes.Transparent
    };

    public Brush StartIconBorder => StartMode switch
    {
        "hold_first" => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
        "start" => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        _ => new SolidColorBrush(Color.FromArgb(0x38, 0x94, 0xA3, 0xB8))
    };

    public Brush StartIconFg => StartMode switch
    {
        "hold_first" => new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5)),
        "start" => new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC)),
        _ => Brushes.Transparent
    };

    public string StartIconTooltip => StartMode switch
    {
        "hold_first" => "ÖNCE: STOP — Klibin ilk karesinde durur (tıkla: değiştir, sağ tık: temizle)",
        "start" => "ÖNCE: START — Doğrudan oynatır (tıkla: değiştir, sağ tık: temizle)",
        _ => "ÖNCE: Boş (STOP / START eklemek için tıklayın)"
    };

    public Geometry? EndSvgData => EndMode switch
    {
        "hold_last" => GeoStop,
        "loop" => GeoLoop,
        "start" => GeoPlay,
        "stop" => GeoBlack,
        _ => null
    };

    public Visibility EndHasIcon => EndMode == "none" ? Visibility.Collapsed : Visibility.Visible;

    public string EndIconLabel => EndMode switch
    {
        "hold_last" => "STOP",
        "loop" => "LOOP",
        "start" => "START",
        "stop" => "SİYAH",
        _ => ""
    };

    public Brush EndIconBg => EndMode switch
    {
        "hold_last" => new SolidColorBrush(Color.FromArgb(0x45, 0xF5, 0x9E, 0x0B)),
        "loop" => new SolidColorBrush(Color.FromArgb(0x45, 0xA8, 0x55, 0xF7)),
        "start" => new SolidColorBrush(Color.FromArgb(0x45, 0x22, 0xC5, 0x5E)),
        "stop" => new SolidColorBrush(Color.FromArgb(0x65, 0x33, 0x41, 0x55)),
        _ => Brushes.Transparent
    };

    public Brush EndIconBorder => EndMode switch
    {
        "hold_last" => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        "loop" => new SolidColorBrush(Color.FromRgb(0xA8, 0x55, 0xF7)),
        "start" => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        "stop" => new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
        _ => new SolidColorBrush(Color.FromArgb(0x38, 0x94, 0xA3, 0xB8))
    };

    public Brush EndIconFg => EndMode switch
    {
        "hold_last" => new SolidColorBrush(Color.FromRgb(0xFD, 0xE6, 0x8A)),
        "loop" => new SolidColorBrush(Color.FromRgb(0xD8, 0xB4, 0xFE)),
        "start" => new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC)),
        "stop" => new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
        _ => Brushes.Transparent
    };

    public string EndIconTooltip => EndMode switch
    {
        "hold_last" => "SONRA: STOP — Klibin son karesinde durur (tıkla: değiştir, sağ tık: temizle)",
        "loop" => "SONRA: LOOP — Klip bitince başa sarıp döner (tıkla: değiştir, sağ tık: temizle)",
        "start" => "SONRA: START — Bitince sıradaki klibi başlatır (tıkla: değiştir, sağ tık: temizle)",
        "stop" => "SONRA: SİYAH — Bitince siyaha düşüp durur (tıkla: değiştir, sağ tık: temizle)",
        _ => "SONRA: Boş (otomatik oynatmaz; STOP / LOOP / START / SİYAH için tıklayın)"
    };

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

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
    private readonly DispatcherTimer _searchDebounceTimer;

    private readonly ObservableCollection<RejiCueItem> _cues = new();
    private readonly List<SearchResultItem> _localMedia = new();
    private readonly ObservableCollection<SearchResultItem> _filteredMedia = new();
    private readonly ObservableCollection<string> _savedPrograms = new();
    private readonly ObservableCollection<RejiTransferRow> _transfers = new();

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _fetchCts;
    private long _activeFetchJobId;
    private readonly Dictionary<string, long> _fileTo202JobId = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _explicitStartOnIds = new();
    private readonly HashSet<string> _explicitEndStopIds = new();
    private readonly HashSet<string> _explicitEndStartIds = new();
    private readonly ICollectionView _cuesView;
    private Point _dragStartPoint;
    private RejiCueItem? _dragSourceItem;
    private string _engineClipsDir = @"D:\Clips4";
    private int _activeRightPanel = 0; // 0=Preview+Trim, 1=Search, 2=Disk, 3=Transfers
    private bool _rightDrawerOpen = true;
    private bool _syncingInlineTrim;
    private long _inlineTrimTotalFrames = 25 * 60;
    private DateTime _lastTransferPollUtc = DateTime.MinValue;

    private bool _pollingStatus;
    private bool _pollingPreview;
    private string _activeItemId = "";
    private bool _activeItemLoop;
    private string _currentTransport = "STOPPED";
    private string _currentHoldState = "";
    private ulong _lastPreviewSeq;

    public MainWindow()
    {
        InitializeComponent();
        _settings = RejiSettings.Load();

        _cuesView = CollectionViewSource.GetDefaultView(_cues);
        _cuesView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RejiCueItem.GroupName)));
        CueGrid.ItemsSource = _cuesView;
        MediaListBox.ItemsSource = _filteredMedia;
        ProgramsListBox.ItemsSource = _savedPrograms;
        TransfersGrid.ItemsSource = _transfers;

        HostBox.Text = _settings.EngineHost;
        PortBox.Text = _settings.EnginePort.ToString();
        PreviewToggleCheck.IsChecked = _settings.PreviewEnabled;
        ApplyTheme(_settings.IsDarkTheme);
        RefreshSavedProgramsList();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _statusTimer.Tick += async (_, _) => await PollStatusTickAsync();

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _previewTimer.Tick += async (_, _) => await PollPreviewTickAsync();

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchDebounceTimer.Tick += async (_, _) =>
        {
            _searchDebounceTimer.Stop();
            await ExecuteSearchAsync();
        };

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

            MediaDirHeaderText.Text = $"🔍 Klip Ara ({clipsDir})";
            DiskDirText.Text = $"Klasör: {clipsDir}";
            SubtitleText.Text = $"Stüdyo VTR Kontrol ({_settings.EngineHost}:{_settings.EnginePort} — {clipsDir})";

            if (r.TryGetProperty("system", out var sys))
            {
                long freeB = GetLong(sys, "clips_disk_free_bytes");
                long totalB = GetLong(sys, "clips_disk_total_bytes");
                if (totalB > 0)
                {
                    double freeGb = freeB / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = totalB / (1024.0 * 1024.0 * 1024.0);
                    double pctUsed = 100.0 * (1.0 - (double)freeB / totalB);
                    DiskUsageBar.Value = Math.Clamp(pctUsed, 0, 100);
                    DiskUsageBar.Foreground = pctUsed > 85
                        ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
                        : new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
                    DiskPercentText.Text = $"%{pctUsed:F0} dolu";
                    DiskFreeTotalText.Text = $"Boş: {freeGb:F0} GB / Toplam: {totalGb:F0} GB";
                }
            }
            DiskClipCountText.Text = $"Kayıtlı Reji Klibi: {_localMedia.Count} dosya";

            if (_rightDrawerOpen && _activeRightPanel == 3 && (DateTime.UtcNow - _lastTransferPollUtc).TotalSeconds >= 2.5)
            {
                _lastTransferPollUtc = DateTime.UtcNow;
                _ = RefreshTransfersAsync();
            }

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
        if (_pollingPreview || !_rpc.IsConnected || PreviewToggleCheck.IsChecked != true || !_rightDrawerOpen || _activeRightPanel != 0)
            return;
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

        var incoming = new List<RejiCueItem>();
        int idx = 1;
        foreach (var it in arr.EnumerateArray())
        {
            string id = GetStr(it, "id");
            string st = GetStr(it, "state", "READY");
            string rawStart = GetStr(it, "start_mode", "auto");
            string rawEnd = GetStr(it, "end_mode", GetBool(it, "loop") ? "loop" : "hold_last");
            string rawCat = GetStr(it, "category", "");
            string uiStart = rawStart == "hold_first"
                ? "hold_first"
                : (_explicitStartOnIds.Contains(id) ? "start" : "none");
            string uiEnd = rawEnd switch
            {
                "loop" => "loop",
                "stop" => "stop",
                "next" => "start",
                "hold_last" => _explicitEndStopIds.Contains(id) ? "hold_last" : "none",
                _ => _explicitEndStartIds.Contains(id) ? "start" : "none"
            };

            incoming.Add(new RejiCueItem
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
                ErrorMessage = GetStr(it, "error_message", ""),
                FileMissing = GetBool(it, "file_missing"),
                Loop = GetBool(it, "loop"),
                GroupName = string.IsNullOrWhiteSpace(rawCat) ? "Genel" : rawCat,
                StartMode = uiStart,
                EndMode = uiEnd
            });
        }

        // In-place update when order/IDs match -> ZERO selection flicker or gray-out!
        bool sameStructure = incoming.Count == _cues.Count;
        if (sameStructure)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                if (_cues[i].Id != incoming[i].Id ||
                    _cues[i].InFrame != incoming[i].InFrame ||
                    _cues[i].OutFrame != incoming[i].OutFrame ||
                    _cues[i].DurationFrames != incoming[i].DurationFrames ||
                    _cues[i].GroupName != incoming[i].GroupName)
                {
                    sameStructure = false;
                    break;
                }
            }
        }

        if (sameStructure)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                _cues[i].State = incoming[i].State;
                _cues[i].HoldState = incoming[i].HoldState;
                _cues[i].ErrorMessage = incoming[i].ErrorMessage;
                _cues[i].FileMissing = incoming[i].FileMissing;
                _cues[i].Loop = incoming[i].Loop;
                if (_cues[i].StartMode != incoming[i].StartMode) _cues[i].StartMode = incoming[i].StartMode;
                if (_cues[i].EndMode != incoming[i].EndMode) _cues[i].EndMode = incoming[i].EndMode;
            }
            return;
        }

        string? selectedId = (CueGrid.SelectedItem as RejiCueItem)?.Id;
        _cues.Clear();
        foreach (var row in incoming) _cues.Add(row);
        if (selectedId != null)
        {
            CueGrid.SelectedItem = _cues.FirstOrDefault(x => x.Id == selectedId);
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
            SetFooter($"Arama: {results.Count} klip ({_archiveSearch.LastSearchDiagnostics})");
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

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        // Reji STOP = Freeze/Hold right on the current frame (no color bars, no black!)
        await _rpc.CallAsync("transport.pause");
        SetFooter("Durduruldu — son karede sabit tutuluyor (PLAY ile devam eder).");
    }

    private async void BtnBlackStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        await _rpc.CallAsync("transport.stop");
        await RefreshPlaylistAsync();
        SetFooter("Çıkış siyaha alındı (STOP).");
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

    private async void BtnQueueNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        var resp = await _rpc.CallAsync("transport.cue", new { item_id = row.Id });
        SetFooter(resp.Ok ? $"Sıraya alındı (CUE): {row.Title}" : $"Sıraya alma hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void BtnAssignGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var selected = CueGrid.SelectedItems.OfType<RejiCueItem>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Gruplamak için listeden en az bir klip seçin.", "Seçim Gerekli", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string grp = (GroupNameCombo.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(grp)) grp = "Genel";

        foreach (var row in selected)
        {
            await _rpc.CallAsync("playlist.update_item", new { item_id = row.Id, category = grp });
            row.GroupName = grp;
        }
        _cuesView.Refresh();
        SetFooter($"{selected.Count} klip '{grp}' grubuna alındı.");
    }

    private async void BtnTakeSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        var resp = await _rpc.CallAsync("transport.jump", new { item_id = row.Id });
        SetFooter(resp.Ok ? $"Yayına verildi (TAKE): {row.Title}" : $"TAKE hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void RowStartIconBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || sender is not Button btn || btn.DataContext is not RejiCueItem row) return;
        // Cycle: none -> hold_first (STOP: ilk karede dur) -> start (START: direkt başla) -> none
        string next = row.StartMode switch
        {
            "none" => "hold_first",
            "hold_first" => "start",
            _ => "none"
        };
        await ApplyRowStartModeAsync(row, next);
    }

    private async void RowStartIconBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_rpc.IsConnected || sender is not Button btn || btn.DataContext is not RejiCueItem row) return;
        await ApplyRowStartModeAsync(row, "none");
    }

    private async Task ApplyRowStartModeAsync(RejiCueItem row, string uiMode)
    {
        row.StartMode = uiMode;
        if (uiMode == "start") _explicitStartOnIds.Add(row.Id); else _explicitStartOnIds.Remove(row.Id);

        string engineStart = uiMode == "hold_first" ? "hold_first" : "auto";
        string engineEnd = row.EndMode switch
        {
            "loop" => "loop",
            "start" => "next",
            "stop" => "stop",
            _ => "hold_last" // Default Reji safety: never auto-play next unless user explicitly sets START
        };
        bool loopOn = row.EndMode == "loop";

        await _rpc.CallAsync("playlist.update_item", new
        {
            item_id = row.Id,
            start_mode = engineStart,
            end_mode = engineEnd,
            loop = loopOn
        });
        SetFooter($"Önce ({row.Title}): {(string.IsNullOrEmpty(row.StartIconLabel) ? "Boş" : row.StartIconLabel)}");
    }

    private async void RowEndIconBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || sender is not Button btn || btn.DataContext is not RejiCueItem row) return;
        // Cycle: none -> hold_last (STOP) -> loop (LOOP) -> start (START/Sonraki) -> stop (SİYAH) -> none
        string next = row.EndMode switch
        {
            "none" => "hold_last",
            "hold_last" => "loop",
            "loop" => "start",
            "start" => "stop",
            _ => "none"
        };
        await ApplyRowEndModeAsync(row, next);
    }

    private async void RowEndIconBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_rpc.IsConnected || sender is not Button btn || btn.DataContext is not RejiCueItem row) return;
        await ApplyRowEndModeAsync(row, "none");
    }

    private async Task ApplyRowEndModeAsync(RejiCueItem row, string uiMode)
    {
        row.EndMode = uiMode;
        if (uiMode == "hold_last") _explicitEndStopIds.Add(row.Id); else _explicitEndStopIds.Remove(row.Id);
        if (uiMode == "start") _explicitEndStartIds.Add(row.Id); else _explicitEndStartIds.Remove(row.Id);

        string engineStart = row.StartMode == "hold_first" ? "hold_first" : "auto";
        // Reji safety rule: "none" (boş) = hold_last (NO auto-advance!); only explicit "start" advances to next!
        string engineEnd = uiMode switch
        {
            "loop" => "loop",
            "start" => "next",
            "stop" => "stop",
            _ => "hold_last"
        };
        bool loopOn = uiMode == "loop";

        await _rpc.CallAsync("playlist.update_item", new
        {
            item_id = row.Id,
            start_mode = engineStart,
            end_mode = engineEnd,
            loop = loopOn
        });
        SetFooter($"Sonra ({row.Title}): {(string.IsNullOrEmpty(row.EndIconLabel) ? "Boş (Otomatik Geçmez)" : row.EndIconLabel)}");
    }

    private async void BtnMoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        int idx = _cues.IndexOf(row);
        if (idx <= 0) return;
        string id = row.Id;
        var resp = await _rpc.CallAsync("playlist.move", new { item_id = id, to_index = idx - 1 });
        if (!resp.Ok) { SetFooter($"Taşınamadı: {resp.Error}"); return; }
        await RefreshPlaylistAsync();
        CueGrid.SelectedItem = _cues.FirstOrDefault(x => x.Id == id);
    }

    private async void BtnMoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        int idx = _cues.IndexOf(row);
        if (idx < 0 || idx >= _cues.Count - 1) return;
        string id = row.Id;
        var resp = await _rpc.CallAsync("playlist.move", new { item_id = id, to_index = idx + 1 });
        if (!resp.Ok) { SetFooter($"Taşınamadı: {resp.Error}"); return; }
        await RefreshPlaylistAsync();
        CueGrid.SelectedItem = _cues.FirstOrDefault(x => x.Id == id);
    }

    private void CueGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Up) { e.Handled = true; BtnMoveUp_Click(sender, e); return; }
            if (key == Key.Down) { e.Handled = true; BtnMoveDown_Click(sender, e); return; }
        }
    }

    private void CueGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(CueGrid);
        _dragSourceItem = null;
        if (e.OriginalSource is DependencyObject dep)
        {
            // Don't start row drag when clicking Önce/Sonra icon buttons
            if (FindVisualParent<Button>(dep) != null) return;
            var row = FindVisualParent<DataGridRow>(dep);
            if (row?.Item is RejiCueItem item && item.State != "ON_AIR")
            {
                _dragSourceItem = item;
            }
        }
    }

    private void CueGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSourceItem == null) return;
        Point pos = e.GetPosition(CueGrid);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _dragSourceItem;
        _dragSourceItem = null;
        DragDrop.DoDragDrop(CueGrid, new DataObject("RejiCueItemId", item.Id), DragDropEffects.Move);
    }

    private void CueGrid_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("RejiCueItemId"))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private async void CueGrid_Drop(object sender, DragEventArgs e)
    {
        if (!_rpc.IsConnected || !e.Data.GetDataPresent("RejiCueItemId")) return;
        e.Handled = true;
        string? srcId = e.Data.GetData("RejiCueItemId") as string;
        if (string.IsNullOrEmpty(srcId)) return;

        int targetIdx = _cues.Count - 1;
        string? targetGroup = null;
        if (e.OriginalSource is DependencyObject dep)
        {
            var targetRow = FindVisualParent<DataGridRow>(dep);
            if (targetRow?.Item is RejiCueItem targetItem)
            {
                int idx = _cues.IndexOf(targetItem);
                if (idx >= 0) targetIdx = idx;
                targetGroup = targetItem.GroupName;
            }
        }

        var srcItem = _cues.FirstOrDefault(x => x.Id == srcId);
        int srcIdx = srcItem != null ? _cues.IndexOf(srcItem) : -1;
        if (srcIdx < 0) return;

        // If dropped onto a different group, adopt target group too
        if (!string.IsNullOrEmpty(targetGroup) && srcItem != null && srcItem.GroupName != targetGroup)
        {
            await _rpc.CallAsync("playlist.update_item", new { item_id = srcId, category = targetGroup });
        }

        if (srcIdx != targetIdx)
        {
            var resp = await _rpc.CallAsync("playlist.move", new { item_id = srcId, to_index = targetIdx });
            if (!resp.Ok)
            {
                SetFooter($"Sürükleme hatası: {resp.Error}");
                return;
            }
        }

        await RefreshPlaylistAsync();
        CueGrid.SelectedItem = _cues.FirstOrDefault(x => x.Id == srcId);
        SetFooter($"↕ Klip taşındı: #{srcIdx + 1} → #{targetIdx + 1}");
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T found) return found;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    // ===== COLLAPSIBLE RIGHT PANEL NAVIGATION (Önizleme+Trim | Arama | Disk | Transfer) =====

    private void ApplyRightDrawerState()
    {
        RightDrawerBorder.Visibility = _rightDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        RightSplitter.Visibility = _rightDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        RightSplitterCol.Width = _rightDrawerOpen ? new GridLength(6) : new GridLength(0);
        RightDrawerCol.Width = _rightDrawerOpen ? new GridLength(370) : new GridLength(0);
        RailBtnToggle.Content = _rightDrawerOpen ? "▶ Gizle" : "◀ Aç";

        PanelPreviewTrim.Visibility = (_rightDrawerOpen && _activeRightPanel == 0) ? Visibility.Visible : Visibility.Collapsed;
        PanelSearch.Visibility      = (_rightDrawerOpen && _activeRightPanel == 1) ? Visibility.Visible : Visibility.Collapsed;
        PanelDisk.Visibility        = (_rightDrawerOpen && _activeRightPanel == 2) ? Visibility.Visible : Visibility.Collapsed;
        PanelTransfers.Visibility   = (_rightDrawerOpen && _activeRightPanel == 3) ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
        var ghostBg = (Brush)Application.Current.Resources["SurfaceAltBrush"];
        var ghostFg = (Brush)Application.Current.Resources["TextPrimaryBrush"];

        void StyleRail(Button b, bool on)
        {
            b.Background = on ? activeBg : ghostBg;
            b.Foreground = on ? Brushes.White : ghostFg;
        }
        StyleRail(RailBtnPreview, _rightDrawerOpen && _activeRightPanel == 0);
        StyleRail(RailBtnSearch, _rightDrawerOpen && _activeRightPanel == 1);
        StyleRail(RailBtnDisk, _rightDrawerOpen && _activeRightPanel == 2);
        StyleRail(RailBtnTransfers, _rightDrawerOpen && _activeRightPanel == 3);
    }

    private void SelectOrToggleRightPanel(int idx)
    {
        if (_rightDrawerOpen && _activeRightPanel == idx)
        {
            _rightDrawerOpen = false;
        }
        else
        {
            _activeRightPanel = idx;
            _rightDrawerOpen = true;
            if (idx == 3) _ = RefreshTransfersAsync();
        }
        ApplyRightDrawerState();
    }

    private void RailBtnToggle_Click(object sender, RoutedEventArgs e)
    {
        _rightDrawerOpen = !_rightDrawerOpen;
        ApplyRightDrawerState();
    }

    private void RailBtnPreview_Click(object sender, RoutedEventArgs e) => SelectOrToggleRightPanel(0);
    private void RailBtnSearch_Click(object sender, RoutedEventArgs e) => SelectOrToggleRightPanel(1);
    private void RailBtnDisk_Click(object sender, RoutedEventArgs e) => SelectOrToggleRightPanel(2);
    private void RailBtnTransfers_Click(object sender, RoutedEventArgs e) => SelectOrToggleRightPanel(3);

    private void BtnOpenTrimPanel_Click(object sender, RoutedEventArgs e)
    {
        _activeRightPanel = 0;
        _rightDrawerOpen = true;
        ApplyRightDrawerState();
        SyncInlineTrimFromSelection();
    }

    private void CueGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncInlineTrimFromSelection();
        if (CueGrid.SelectedItem is RejiCueItem row)
        {
            if (!string.IsNullOrWhiteSpace(row.ErrorMessage))
                SetFooter($"⚠ HATA ({row.Title}): {row.ErrorMessage}");
            else if (row.FileMissing)
                SetFooter($"⚠ EKSİK DOSYA ({row.Title}): 206 D:\\Clips4 içinde bulunamadı (transfer bekleniyor)");
        }
    }

    private void SyncInlineTrimFromSelection()
    {
        if (CueGrid.SelectedItem is not RejiCueItem row)
        {
            InlineTrimTitle.Text = "Listeden bir klip seçin...";
            return;
        }
        InlineTrimTitle.Text = row.Title;
        _inlineTrimTotalFrames = Math.Max(25, Math.Max(row.OutFrame, row.InFrame + row.DurationFrames));
        long curIn = Math.Clamp(row.InFrame, 0, _inlineTrimTotalFrames - 1);
        long curOut = (row.OutFrame > curIn && row.OutFrame <= _inlineTrimTotalFrames) ? row.OutFrame : _inlineTrimTotalFrames;

        _syncingInlineTrim = true;
        TrimCursorSlider.Maximum = _inlineTrimTotalFrames;
        TrimCursorSlider.Value = curIn;
        TrimTotalTcText.Text = $"/ {TrimDialog.FramesToTc( _inlineTrimTotalFrames )}";
        TrimCursorTcText.Text = $"{TrimDialog.FramesToTc(curIn)} (Kare: {curIn})";
        InlineInTcBox.Text = TrimDialog.FramesToTc(curIn);
        InlineOutTcBox.Text = TrimDialog.FramesToTc(curOut);
        _syncingInlineTrim = false;
        InlineTrimEffText.Text = $"Süre: {TrimDialog.FramesToTc(Math.Max(0, curOut - curIn))}";
    }

    private void TrimCursorSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingInlineTrim || TrimCursorTcText == null) return;
        long f = (long)TrimCursorSlider.Value;
        TrimCursorTcText.Text = $"{TrimDialog.FramesToTc(f)} (Kare: {f})";
    }

    private void JogCursor(long deltaFrames)
    {
        long next = Math.Clamp((long)TrimCursorSlider.Value + deltaFrames, 0, _inlineTrimTotalFrames);
        TrimCursorSlider.Value = next;
    }

    private void BtnJogM10s_Click(object sender, RoutedEventArgs e) => JogCursor(-250);
    private void BtnJogM1s_Click(object sender, RoutedEventArgs e)  => JogCursor(-25);
    private void BtnJogM1f_Click(object sender, RoutedEventArgs e)  => JogCursor(-1);
    private void BtnJogP1f_Click(object sender, RoutedEventArgs e)  => JogCursor(+1);
    private void BtnJogP1s_Click(object sender, RoutedEventArgs e)  => JogCursor(+25);
    private void BtnJogP10s_Click(object sender, RoutedEventArgs e) => JogCursor(+250);

    private void BtnJumpToIn_Click(object sender, RoutedEventArgs e)
    {
        long f = Math.Clamp(TrimDialog.ParseTc(InlineInTcBox.Text, 0), 0, _inlineTrimTotalFrames);
        TrimCursorSlider.Value = f;
    }

    private void BtnJumpToOut_Click(object sender, RoutedEventArgs e)
    {
        long f = Math.Clamp(TrimDialog.ParseTc(InlineOutTcBox.Text, _inlineTrimTotalFrames), 0, _inlineTrimTotalFrames);
        TrimCursorSlider.Value = f;
    }

    private void BtnMarkIn_Click(object sender, RoutedEventArgs e)
    {
        long f = (long)TrimCursorSlider.Value;
        long outF = TrimDialog.ParseTc(InlineOutTcBox.Text, _inlineTrimTotalFrames);
        if (f >= outF) outF = Math.Min(_inlineTrimTotalFrames, f + 25);
        InlineInTcBox.Text = TrimDialog.FramesToTc(f);
        InlineOutTcBox.Text = TrimDialog.FramesToTc(outF);
        InlineTrimEffText.Text = $"Süre: {TrimDialog.FramesToTc(Math.Max(0, outF - f))}";
    }

    private void BtnMarkOut_Click(object sender, RoutedEventArgs e)
    {
        long f = (long)TrimCursorSlider.Value;
        long inF = TrimDialog.ParseTc(InlineInTcBox.Text, 0);
        if (f <= inF) inF = Math.Max(0, f - 25);
        InlineInTcBox.Text = TrimDialog.FramesToTc(inF);
        InlineOutTcBox.Text = TrimDialog.FramesToTc(f);
        InlineTrimEffText.Text = $"Süre: {TrimDialog.FramesToTc(Math.Max(0, f - inF))}";
    }

    private async void BtnApplyInlineTrim_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        long i = Math.Max(0, TrimDialog.ParseTc(InlineInTcBox.Text, 0));
        long o = TrimDialog.ParseTc(InlineOutTcBox.Text, _inlineTrimTotalFrames);
        if (o <= i)
        {
            MessageBox.Show("OUT noktası IN noktasından büyük olmalıdır.", "Geçersiz Trim", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var resp = await _rpc.CallAsync("playlist.update_item", new { item_id = row.Id, in_frame = i, out_frame = o });
        SetFooter(resp.Ok ? $"Trim motora gönderildi: {row.Title} ({TrimDialog.FramesToTc(i)}–{TrimDialog.FramesToTc(o)})" : $"Trim hatası: {resp.Error}");
        await RefreshPlaylistAsync();
    }

    private async void BtnResetInlineTrim_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || CueGrid.SelectedItem is not RejiCueItem row) return;
        var resp = await _rpc.CallAsync("playlist.update_item", new { item_id = row.Id, in_frame = 0L, out_frame = _inlineTrimTotalFrames });
        SetFooter(resp.Ok ? $"Trim sıfırlandı: {row.Title}" : $"Hata: {resp.Error}");
        await RefreshPlaylistAsync();
        SyncInlineTrimFromSelection();
    }

    // ===== DISK CLEANUP & 202 TRANSFER STATUS =====

    private async void BtnDiskDryRun_Click(object sender, RoutedEventArgs e) => await RunDiskCleanupAsync(dryRun: true);
    private async void BtnDiskCleanNow_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Aktif Reji listesinde olmayan ve 24 saatten eski klipler D:\\Clips4 içinden silinsin mi?",
            "Disk Temizle", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await RunDiskCleanupAsync(dryRun: false);
    }

    private async Task RunDiskCleanupAsync(bool dryRun)
    {
        if (!_rpc.IsConnected) return;
        var resp = await _rpc.CallAsync("clips.cleanup_unused", new { min_age_hours = 24, dry_run = dryRun }, timeoutMs: 30000);
        if (!resp.Ok) { DiskCleanupResultText.Text = $"Hata: {resp.Error}"; return; }
        var r = resp.Result;
        long scanned = GetLong(r, "total_scanned");
        long prot = GetLong(r, "protected_count");
        long cand = GetLong(r, "candidate_count");
        long del = GetLong(r, "deleted_count");
        double candGb = r.TryGetProperty("candidate_gb", out var cg) && cg.TryGetDouble(out double v1) ? v1 : 0;
        double freedGb = r.TryGetProperty("freed_gb", out var fg) && fg.TryGetDouble(out double v2) ? v2 : 0;

        DiskCleanupResultText.Text = dryRun
            ? $"[ÖNİZLEME] Taranan: {scanned} | Korumalı: {prot} | Silinebilir: {cand} dosya ({candGb:F2} GB)"
            : $"[TEMİZLENDİ] Silinen: {del} dosya | Boşaltılan alan: {freedGb:F2} GB";
        if (!dryRun) await RefreshMediaLibraryAsync();
    }

    private async void BtnRefreshTransfers_Click(object sender, RoutedEventArgs e) => await RefreshTransfersAsync();

    private async void BtnCancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (TransfersGrid.SelectedItem is not RejiTransferRow row || row.JobId <= 0)
        {
            MessageBox.Show("İptal etmek için tablodan bir transfer satırı seçin.", "Seçim Gerekli", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var (ok, msg) = await RejiArchiveSearchService.CancelTransferJobAsync(row.JobId, _settings);
        SetFooter(msg);
        await RefreshTransfersAsync();
    }

    private async void BtnRetryTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (TransfersGrid.SelectedItem is not RejiTransferRow row || row.JobId <= 0)
        {
            MessageBox.Show("Tekrar denemek için tablodan bir transfer satırı seçin.", "Seçim Gerekli", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var (ok, msg) = await RejiArchiveSearchService.RetryTransferJobAsync(row.JobId, _settings);
        SetFooter(msg);
        await RefreshTransfersAsync();
    }

    private async Task RefreshTransfersAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.OrchestratorProxyUrl) || string.IsNullOrWhiteSpace(_settings.OrchestratorApiKey))
        {
            TransferSummaryText.Text = "202 Proxy / API anahtarı ayarlı değil";
            return;
        }
        try
        {
            using var http = new HttpClient
            {
                BaseAddress = new Uri(_settings.OrchestratorProxyUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(5)
            };
            http.DefaultRequestHeaders.Add("X-API-Key", _settings.OrchestratorApiKey.Trim());
            string bdate = DateTime.Now.ToString("yyyy-MM-dd");
            using var resp = await http.GetAsync(
                $"api/v1/transfers?broadcast_date={Uri.EscapeDataString(bdate)}&channel_code={Uri.EscapeDataString(_settings.RejiChannelCode)}");
            if (!resp.IsSuccessStatusCode) return;

            string raw = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            long? selId = (TransfersGrid.SelectedItem as RejiTransferRow)?.JobId;
            _transfers.Clear();
            if (doc.RootElement.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array)
            {
                foreach (var j in jobs.EnumerateArray())
                {
                    long jid = GetLong(j, "id");
                    double pct = j.TryGetProperty("progress_pct", out var p) && p.TryGetDouble(out double pv) ? pv : 0;
                    double spd = j.TryGetProperty("speed_mbps", out var s) && s.TryGetDouble(out double sv) ? sv : 0;
                    string fn = GetStr(j, "target_file_name", "-");
                    if (jid > 0 && !string.IsNullOrWhiteSpace(fn)) _fileTo202JobId[fn] = jid;
                    _transfers.Add(new RejiTransferRow
                    {
                        JobId = jid,
                        Status = GetStr(j, "status", "-"),
                        FileName = fn,
                        ProgressText = $"{pct:F0}%",
                        SpeedText = spd > 0.1 ? $"{spd:F1} MB/s" : "-",
                        ErrorMessage = GetStr(j, "error_message", "")
                    });
                }
            }
            if (selId.HasValue)
                TransfersGrid.SelectedItem = _transfers.FirstOrDefault(x => x.JobId == selId.Value);
            TransferSummaryText.Text = $"Bugünkü Reji aktarımları: {_transfers.Count} kayıt ({DateTime.Now:HH:mm:ss})";
        }
        catch (Exception ex)
        {
            TransferSummaryText.Text = $"202 bağlantı hatası: {ex.Message}";
        }
    }

    private async void BtnDeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var selected = CueGrid.SelectedItems.OfType<RejiCueItem>().ToList();
        if (selected.Count == 0) return;

        foreach (var row in selected)
        {
            var resp = await _rpc.CallAsync("playlist.remove", new { item_id = row.Id });
            string fn = Path.GetFileName(row.FilePath ?? "");
            if (!string.IsNullOrWhiteSpace(fn) && _fileTo202JobId.TryGetValue(fn, out long jid) && jid > 0)
            {
                await RejiArchiveSearchService.CancelTransferJobAsync(jid, _settings);
                _fileTo202JobId.Remove(fn);
            }
            SetFooter(resp.Ok ? $"Silindi (varsa 202 transferi iptal edildi): {row.Title}" : $"Silinemedi: {resp.Error}");
        }
        await RefreshPlaylistAsync();
        if (_activeRightPanel == 3) await RefreshTransfersAsync();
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

    private async void BtnPreviewSearchClip_Click(object sender, RoutedEventArgs e)
    {
        if (MediaListBox.SelectedItem is not SearchResultItem m)
        {
            MessageBox.Show("İzlemek için arama sonuçlarından bir klip seçin.", "Seçim Gerekli", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SetFooter($"Önizleme için dosya aranıyor: {m.DisplayTitle}...");
        string? resolved = await Task.Run(() =>
        {
            if (m.IsLocalReady)
            {
                string unc = Path.Combine(_settings.RejiTargetShareUnc, Path.GetFileName(m.FileName));
                if (File.Exists(m.FullPath)) return m.FullPath;
                if (File.Exists(unc)) return unc;
            }
            return RejiArchiveSearchService.ResolveExistingSourcePath(m, _settings);
        });

        string pathToOpen = resolved ?? RejiArchiveSearchService.RewriteNasPath(m.FullPath);
        var dlg = new ClipPreviewDialog(m.DisplayTitle, pathToOpen) { Owner = this };
        dlg.ShowDialog();
        if (dlg.UserRequestedAdd)
        {
            await AddSelectedMediaAsync();
        }
    }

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

        var existingLocal = _localMedia.FirstOrDefault(x =>
            string.Equals(x.FileName, m.FileName, StringComparison.OrdinalIgnoreCase));
        bool alreadyOn206 = m.IsLocalReady || existingLocal != null;

        string engineTargetPath = existingLocal != null
            ? existingLocal.FullPath
            : Path.Combine(_engineClipsDir, Path.GetFileName(m.FileName));
        string clipTitle = string.IsNullOrWhiteSpace(m.DisplayTitle)
            ? Path.GetFileNameWithoutExtension(m.FileName)
            : m.DisplayTitle;

        // 1) Klip ANINDA listeye girsin — görsel olarak boş başlar ve OTOMATİK SONRAKİNE GEÇMEZ (hold_last)!
        string activeGroup = (GroupNameCombo?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(activeGroup)) activeGroup = "Genel";
        var addResp = await _rpc.CallAsync("playlist.add_clip", new
        {
            path = engineTargetPath,
            title = clipTitle,
            category = activeGroup,
            start_mode = "auto",
            end_mode = "hold_last",
            loop = false,
            allow_missing = true,
            expected_duration_frames = m.DurationFrames
        });

        if (!addResp.Ok)
        {
            SetFooter($"Listeye eklenemedi: {addResp.Error}");
            return;
        }

        await RefreshPlaylistAsync();

        if (alreadyOn206)
        {
            SetFooter($"Listeye eklendi (Reji'de hazır): {clipTitle}");
            return;
        }

        // 2) Klip listeye girdikten SONRA arka planda 202 üzerinden transfer başlasın!
        SetFooter($"Listeye eklendi → 202 transfer başlatılıyor: {clipTitle}");
        _ = StartBackgroundFetchForClipAsync(m, clipTitle);
    }

    private async Task StartBackgroundFetchForClipAsync(SearchResultItem m, string clipTitle)
    {
        var localCts = new CancellationTokenSource();
        _fetchCts = localCts;
        var ct = localCts.Token;

        FetchProgressPanel.Visibility = Visibility.Visible;
        FetchProgressBar.Value = 2;
        FetchStatusText.Text = $"202 kuyruğa alınıyor: {clipTitle}...";

        var prog = new Progress<(int Percent, double SpeedMBps, string Status)>(p =>
        {
            FetchProgressBar.Value = p.Percent;
            FetchStatusText.Text = p.Status;
        });

        var fetchRes = _settings.UseTransferService202
            ? await RejiArchiveSearchService.FetchVia202TransferServiceAsync(
                m, _engineClipsDir, _settings, prog, ct,
                onJobCreated: jid =>
                {
                    _activeFetchJobId = jid;
                    _fileTo202JobId[Path.GetFileName(m.FileName)] = jid;
                })
            : await RejiArchiveSearchService.FetchToRejiClipsAsync(
                m, _engineClipsDir, _settings, prog, ct);

        FetchProgressPanel.Visibility = Visibility.Collapsed;

        if (!fetchRes.Ok)
        {
            SetFooter($"Transfer hatası ({clipTitle}): {fetchRes.Error}");
            return;
        }

        // Transfer tamamlandı -> 206 dosyayı doğrulasın ve satır HAZIR olsun
        await _rpc.CallAsync("playlist.verify_files");
        await RefreshMediaLibraryAsync();
        await RefreshPlaylistAsync();
        if (_activeRightPanel == 3) await RefreshTransfersAsync();
        SetFooter($"✓ Transfer tamamlandı ve yayına hazır: {clipTitle}");
    }

    private async void BtnCancelFetch_Click(object sender, RoutedEventArgs e)
    {
        _fetchCts?.Cancel();
        if (_activeFetchJobId > 0)
        {
            long jid = _activeFetchJobId;
            _activeFetchJobId = 0;
            var (_, msg) = await RejiArchiveSearchService.CancelTransferJobAsync(jid, _settings);
            SetFooter(msg);
            if (_activeRightPanel == 3) await RefreshTransfersAsync();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchScopeCombo == null || MediaListBox == null) return;
        string q = (SearchBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(q))
        {
            _searchDebounceTimer.Stop();
            _filteredMedia.Clear();
            foreach (var m in _localMedia) _filteredMedia.Add(m);
            return;
        }
        // Auto-trigger full Reji + MAM + Yayın Arşivi HighRes search 350ms after typing stops
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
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
                EndMode = c.EndMode,
                GroupName = c.GroupName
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
            category = string.IsNullOrWhiteSpace(x.GroupName) ? "Genel" : x.GroupName,
            in_frame = x.InFrame,
            out_frame = x.OutFrame,
            loop = x.EndMode == "loop",
            start_mode = x.StartMode == "hold_first" ? "hold_first" : "auto",
            end_mode = x.EndMode switch { "loop" => "loop", "start" => "next", "stop" => "stop", _ => "hold_last" },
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
