using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace BroadcastRejiUI;

public partial class ClipPreviewDialog : Window
{
    private static LibVLC? _sharedVlc;
    private static bool _vlcInitialized;

    private readonly string _mediaPath;
    private MediaPlayer? _mp;
    private Media? _media;
    private readonly DispatcherTimer _uiTimer;
    private bool _dragging;

    public bool UserRequestedAdd { get; private set; }

    public ClipPreviewDialog(string title, string filePath)
    {
        InitializeComponent();
        _mediaPath = filePath;
        TitleText.Text = title;
        PathText.Text = filePath;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += UiTimer_Tick;

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_mediaPath) || !File.Exists(_mediaPath))
        {
            ErrorOverlayText.Text = $"Dosyaya erişilemedi:\n{_mediaPath}";
            ErrorOverlayText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            if (!_vlcInitialized)
            {
                Core.Initialize();
                _sharedVlc = new LibVLC("--no-video-title-show", "--avcodec-hw=none");
                _vlcInitialized = true;
            }

            _mp = new MediaPlayer(_sharedVlc!);
            VlcView.MediaPlayer = _mp;
            _media = new Media(_sharedVlc!, new Uri(_mediaPath));
            _mp.Volume = (int)VolSlider.Value;
            _mp.Play(_media);
            _uiTimer.Start();
        }
        catch (Exception ex)
        {
            ErrorOverlayText.Text = $"Önizleme başlatılamadı:\n{ex.Message}";
            ErrorOverlayText.Visibility = Visibility.Visible;
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _uiTimer.Stop();
        try
        {
            if (_mp != null)
            {
                _mp.Stop();
                VlcView.MediaPlayer = null;
                _mp.Dispose();
                _mp = null;
            }
            _media?.Dispose();
            _media = null;
        }
        catch { }
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_mp == null) return;
        long len = _mp.Length;
        long cur = _mp.Time;
        if (len > 0)
        {
            TotTimeText.Text = FormatMs(len);
            CurTimeText.Text = FormatMs(cur);
            if (!_dragging)
                SeekSlider.Value = Math.Clamp(1000.0 * cur / len, 0, 1000);
        }
        BtnPlayPause.Content = _mp.IsPlaying ? "⏸ Duraklat" : "▶ Oynat";
    }

    private static string FormatMs(long ms)
    {
        if (ms < 0) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_mp == null) return;
        if (_mp.IsPlaying) _mp.Pause();
        else _mp.Play();
    }

    private void BtnBack5_Click(object sender, RoutedEventArgs e)
    {
        if (_mp != null && _mp.Length > 0)
            _mp.Time = Math.Max(0, _mp.Time - 5000);
    }

    private void BtnFwd5_Click(object sender, RoutedEventArgs e)
    {
        if (_mp != null && _mp.Length > 0)
            _mp.Time = Math.Min(_mp.Length - 200, _mp.Time + 5000);
    }

    private void SeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _dragging = true;
    private void SeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        if (_mp != null && _mp.Length > 0)
            _mp.Time = (long)(_mp.Length * (SeekSlider.Value / 1000.0));
    }

    private void VolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_mp != null) _mp.Volume = (int)VolSlider.Value;
    }

    private void BtnAddAndClose_Click(object sender, RoutedEventArgs e)
    {
        UserRequestedAdd = true;
        Close();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
