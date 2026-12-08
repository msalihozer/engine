using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace BroadcastControlUI.Controls;

public partial class ClipPlayerPanel : UserControl
{
    private static LibVLC? _sharedLibVlc;
    private static readonly object _vlcInitLock = new();

    private MediaPlayer? _player;
    private Media? _currentMedia;
    private readonly DispatcherTimer _uiTimer;
    private bool _draggingSlider;
    private bool _muted;
    private int _lastVolume = 80;

    private string _playlistItemId = "";
    private string _loadedPath = "";
    private long _totalDurationMs;
    private long _inFrame;
    private long _outFrame = -1;

    public event Action<string, long, long>? SaveTrimRequested;
    public event Action? PopOutRequested;
    public event Action? FullscreenRequested;

    public bool IsPoppedOut
    {
        get => PopOutBtn.Visibility == Visibility.Collapsed;
        set => PopOutBtn.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
    }

    public ClipPlayerPanel()
    {
        InitializeComponent();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _uiTimer.Tick += UiTimer_Tick;
    }

    private bool EnsurePlayerInitialized()
    {
        if (_player != null) return true;
        try
        {
            lock (_vlcInitLock)
            {
                if (_sharedLibVlc == null)
                {
                    Core.Initialize();
                    _sharedLibVlc = new LibVLC(
                        "--no-video-title-show",
                        "--quiet",
                        "--avcodec-hw=any",
                        "--file-caching=400",
                        "--network-caching=600");
                }
            }
            _player = new MediaPlayer(_sharedLibVlc);
            _player.Volume = _lastVolume;
            _player.EncounteredError += (_, _) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    PlaceholderOverlay.Visibility = Visibility.Visible;
                    PlaceholderStatusText.Text = $"Medya oynatma hatası (dosya okunamadı veya erişim engellendi):\n{_loadedPath}";
                    SetFeedback("✖ Dosya oynatılamadı — ağ paylaşım erişimini veya dosya biçimini kontrol edin.", isError: true);
                });
            };
            VideoSurface.MediaPlayer = _player;
            return true;
        }
        catch (Exception ex)
        {
            PlaceholderOverlay.Visibility = Visibility.Visible;
            PlaceholderStatusText.Text = $"Oynatıcı başlatılamadı (LibVLC): {ex.Message}";
            return false;
        }
    }

    public void ShowLoadingState(string title, string statusMessage)
    {
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "Klip hazırlanıyor..." : title;
        MetaText.Text = statusMessage;
        PlaceholderOverlay.Visibility = Visibility.Visible;
        PlaceholderStatusText.Text = statusMessage;
        StatusFeedbackText.Text = "";
    }

    public void LoadClip(string title, string playablePath, string playlistItemId, long existingInFrame, long existingOutFrame, long expectedDurationFrames = 0, bool autoPlay = false, string? sourceLabel = null)
    {
        _playlistItemId = playlistItemId ?? "";
        _loadedPath = playablePath ?? "";
        _inFrame = Math.Max(0, existingInFrame);
        _outFrame = existingOutFrame > 0 ? existingOutFrame : -1;
        _totalDurationMs = expectedDurationFrames > 0 ? expectedDurationFrames * 40L : 0L;

        TitleText.Text = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(_loadedPath) : title;
        MetaText.Text = string.IsNullOrWhiteSpace(sourceLabel)
            ? $"Kaynak: {_loadedPath}"
            : $"{sourceLabel}  •  {_loadedPath}";
        StatusFeedbackText.Text = "";

        SaveTrimBtn.IsEnabled = !string.IsNullOrEmpty(_playlistItemId);
        SaveTrimBtn.Content = !string.IsNullOrEmpty(_playlistItemId)
            ? "💾 Trim Bilgilerini Kaydet & Motora Gönder"
            : "ℹ Ön İzleme Modu (Trim kaydetmek için listeden klip seçin)";

        UpdateTrimDisplays();

        if (string.IsNullOrWhiteSpace(_loadedPath))
        {
            StopPlayback();
            PlaceholderOverlay.Visibility = Visibility.Visible;
            PlaceholderStatusText.Text = "Bu klip 172.30.6.70 Yayın Arşivi veya TV MAM alanında bulunamadı.";
            return;
        }

        if (!File.Exists(_loadedPath))
        {
            StopPlayback();
            PlaceholderOverlay.Visibility = Visibility.Visible;
            PlaceholderStatusText.Text = $"Dosyaya erişilemedi:\n{_loadedPath}\n(172.30.6.70 ağ paylaşım erişimini kontrol edin)";
            return;
        }

        if (!EnsurePlayerInitialized() || _player == null || _sharedLibVlc == null) return;

        // Defer playback until VideoSurface has created its native HWND (prevents detached popup or blank video!)
        void StartPlaybackCore()
        {
            if (_player == null || _sharedLibVlc == null) return;
            try
            {
                if (VideoSurface.MediaPlayer != _player)
                    VideoSurface.MediaPlayer = _player;

                _player.Stop();
                _currentMedia?.Dispose();
                // FromType.FromPath uses native Windows UNC path directly (\\172.30.6.70\...) — far more reliable than Uri!
                _currentMedia = new Media(_sharedLibVlc, _loadedPath, FromType.FromPath);
                _player.Media = _currentMedia;
                PlaceholderOverlay.Visibility = Visibility.Collapsed;

                _player.Play();
                if (_inFrame > 0)
                {
                    long startMs = _inFrame * 40L;
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
                    {
                        await Task.Delay(250);
                        if (_player != null && _player.Length > 0)
                            _player.Time = Math.Clamp(startMs, 0, _player.Length);
                        if (!autoPlay && _player != null && _player.IsPlaying)
                            _player.SetPause(true);
                    });
                }
                else if (!autoPlay)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
                    {
                        await Task.Delay(280);
                        if (_player != null && _player.IsPlaying)
                            _player.SetPause(true);
                    });
                }

                _uiTimer.Start();
                PlayPauseBtn.Content = autoPlay ? "⏸ Duraklat" : "▶ Oynat";
            }
            catch (Exception ex)
            {
                PlaceholderOverlay.Visibility = Visibility.Visible;
                PlaceholderStatusText.Text = $"Medya açılamadı: {ex.Message}";
            }
        }

        if (VideoSurface.IsLoaded)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, StartPlaybackCore);
        }
        else
        {
            RoutedEventHandler? onLoaded = null;
            onLoaded = (_, _) =>
            {
                VideoSurface.Loaded -= onLoaded;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, StartPlaybackCore);
            };
            VideoSurface.Loaded += onLoaded;
        }
    }

    public void StopPlayback()
    {
        _uiTimer.Stop();
        try
        {
            if (_player != null && (_player.IsPlaying || _player.State == VLCState.Paused))
                _player.Stop();
        }
        catch { }
        PlayPauseBtn.Content = "▶ Oynat";
    }

    public void PausePlayback()
    {
        try
        {
            if (_player != null && _player.IsPlaying)
                _player.SetPause(true);
        }
        catch { }
        PlayPauseBtn.Content = "▶ Oynat";
    }

    public void RebindVideoSurface()
    {
        if (_player == null) return;
        bool wasPlaying = _player.IsPlaying;
        long posMs = _player.Time;
        VideoSurface.MediaPlayer = null;
        VideoSurface.MediaPlayer = _player;
        if (posMs > 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                try
                {
                    if (_player != null)
                    {
                        _player.Time = posMs;
                        if (!wasPlaying && _player.IsPlaying) _player.SetPause(true);
                    }
                }
                catch { }
            });
        }
    }

    public void SetFeedback(string message, bool isError = false)
    {
        StatusFeedbackText.Text = message;
        var res = Application.Current.Resources;
        StatusFeedbackText.Foreground = (System.Windows.Media.Brush)res[isError ? "StatusErrFg" : "StatusOkFg"];
    }

    public void DisposePlayer()
    {
        _uiTimer.Stop();
        try
        {
            VideoSurface.MediaPlayer = null;
            _player?.Stop();
            _player?.Dispose();
            _player = null;
            _currentMedia?.Dispose();
            _currentMedia = null;
        }
        catch { }
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_player == null) return;

        long len = _player.Length;
        if (len > 0) _totalDurationMs = len;
        long cur = Math.Max(0, _player.Time);

        long curFrame = MsToFrames(cur);
        CurrentTcText.Text = FramesToDotTc(curFrame);
        CurrentFrameText.Text = $" (Kare: {curFrame:N0})";
        TotalTcText.Text = "/ " + FramesToDotTc(MsToFrames(_totalDurationMs));

        if (!_draggingSlider && _totalDurationMs > 0)
        {
            SeekSlider.Maximum = _totalDurationMs;
            SeekSlider.Value = Math.Clamp(cur, 0, _totalDurationMs);
        }

        PlayPauseBtn.Content = _player.IsPlaying ? "⏸ Duraklat" : "▶ Oynat";
    }

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null || _currentMedia == null) return;
        if (_player.IsPlaying)
        {
            _player.SetPause(true);
            PlayPauseBtn.Content = "▶ Oynat";
        }
        else
        {
            if (_player.State == VLCState.Ended || _player.State == VLCState.Stopped)
                _player.Play(_currentMedia);
            else
                _player.Play();
            PlaceholderOverlay.Visibility = Visibility.Collapsed;
            _uiTimer.Start();
            PlayPauseBtn.Content = "⏸ Duraklat";
        }
    }

    private void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        CurrentTcText.Text = "00:00:00.00";
        CurrentFrameText.Text = " (Kare: 0)";
        SeekSlider.Value = 0;
    }

    private void StepBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null || sender is not Button btn || !long.TryParse(btn.Tag?.ToString(), out long deltaMs)) return;

        // Forward 1 frame: use LibVLC native NextFrame() when paused for exact frame stepping
        if (deltaMs == 40)
        {
            if (_player.IsPlaying) _player.SetPause(true);
            _player.NextFrame();
            return;
        }

        long cur = Math.Max(0, _player.Time);
        long max = _totalDurationMs > 0 ? _totalDurationMs : long.MaxValue;
        long next = Math.Clamp(cur + deltaMs, 0, max);
        _player.Time = next;
        long f = MsToFrames(next);
        CurrentTcText.Text = FramesToDotTc(f);
        CurrentFrameText.Text = $" (Kare: {f:N0})";
    }

    private void SeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _draggingSlider = true;

    private void SeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _draggingSlider = false;
        if (_player != null && _totalDurationMs > 0)
        {
            _player.Time = (long)SeekSlider.Value;
        }
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_draggingSlider && _player != null && _totalDurationMs > 0)
        {
            long ms = (long)SeekSlider.Value;
            _player.Time = ms;
            long f = MsToFrames(ms);
            CurrentTcText.Text = FramesToDotTc(f);
            CurrentFrameText.Text = $" (Kare: {f:N0})";
        }
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        if (_player != null) _player.Mute = _muted;
        MuteBtn.Content = _muted ? "🔇" : "🔊";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _lastVolume = (int)Math.Round(VolumeSlider.Value);
        if (_player != null) _player.Volume = _lastVolume;
    }

    private void MarkInBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null) return;
        long curFrame = MsToFrames(Math.Max(0, _player.Time));
        _inFrame = curFrame;
        if (_outFrame > 0 && _outFrame <= _inFrame)
            _outFrame = -1;
        UpdateTrimDisplays();
        SetFeedback($"✓ Trim Giriş işaretlendi: {FramesToDotTc(_inFrame)} (Kare {_inFrame})");
    }

    private void MarkOutBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null) return;
        long curFrame = MsToFrames(Math.Max(0, _player.Time));
        if (curFrame <= _inFrame)
        {
            SetFeedback("⚠ Trim Çıkış noktası Trim Giriş'ten büyük olmalıdır.", isError: true);
            return;
        }
        _outFrame = curFrame;
        UpdateTrimDisplays();
        SetFeedback($"✓ Trim Çıkış işaretlendi: {FramesToDotTc(_outFrame)} (Kare {_outFrame})");
    }

    private void JumpToInBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null) return;
        _player.Time = _inFrame * 40L;
    }

    private void JumpToOutBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player == null || _outFrame <= 0) return;
        _player.Time = _outFrame * 40L;
    }

    private void ResetTrimBtn_Click(object sender, RoutedEventArgs e)
    {
        _inFrame = 0;
        _outFrame = -1;
        UpdateTrimDisplays();
        SetFeedback("Trim noktaları sıfırlandı (Kaydet'e basarak motora gönderin).");
    }

    private void SaveTrimBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_playlistItemId)) return;
        SaveTrimRequested?.Invoke(_playlistItemId, _inFrame, _outFrame);
    }

    private void PopOutBtn_Click(object sender, RoutedEventArgs e) => PopOutRequested?.Invoke();
    private void FullscreenBtn_Click(object sender, RoutedEventArgs e) => FullscreenRequested?.Invoke();

    private void UpdateTrimDisplays()
    {
        TrimInDisplayText.Text = FramesToDotTc(_inFrame);
        TrimOutDisplayText.Text = _outFrame > 0 ? FramesToDotTc(_outFrame) : "SON";

        long totalFrames = MsToFrames(_totalDurationMs);
        long effOut = _outFrame > 0 ? _outFrame : totalFrames;
        long netFrames = Math.Max(0, effOut - _inFrame);
        TrimDurationText.Text = effOut > 0 ? $"Net Süre: {FramesToDotTc(netFrames)}" : "Net Süre: --";
    }

    public static long MsToFrames(long ms) => Math.Max(0, (long)Math.Round(ms / 40.0));

    public static string FramesToDotTc(long frames)
    {
        long f = Math.Max(0, frames);
        long ff = f % 25;
        long sec = f / 25;
        return $"{sec / 3600:D2}:{(sec % 3600) / 60:D2}:{sec % 60:D2}.{ff:D2}";
    }
}
