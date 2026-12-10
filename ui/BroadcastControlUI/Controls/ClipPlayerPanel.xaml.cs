using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace BroadcastControlUI.Controls;

public partial class ClipPlayerPanel : UserControl
{
    private const int VideoWidth = 960;
    private const int VideoHeight = 540;
    private const int VideoStride = VideoWidth * 4;
    private const int FrameByteSize = VideoStride * VideoHeight;

    private static LibVLC? _sharedLibVlc;
    private static readonly object _vlcInitLock = new();

    private VlcMediaPlayer? _player;
    private Media? _currentMedia;
    private readonly SemaphoreSlim _opLock = new(1, 1);

    // Pinned double-buffer for tear-free LibVLC RV32 -> WPF WriteableBitmap rendering
    private byte[]? _vlcDecodeBuffer;
    private byte[]? _frontFrameBuffer;
    private GCHandle _vlcBufferHandle;
    private IntPtr _vlcBufferPtr = IntPtr.Zero;
    private readonly object _frameLock = new();
    private WriteableBitmap? _videoBitmap;
    private int _blitPending;
    private int _hasValidFrame;

    // Keep callback delegates rooted so GC NEVER collects them while native LibVLC holds pointers!
    private VlcMediaPlayer.LibVLCVideoLockCb? _lockCb;
    private VlcMediaPlayer.LibVLCVideoUnlockCb? _unlockCb;
    private VlcMediaPlayer.LibVLCVideoDisplayCb? _displayCb;

    private readonly DispatcherTimer _uiTimer;
    private bool _disposed;
    private int _loadGeneration;
    private volatile bool _pendingPauseOnFirstFrame;
    private volatile bool _userRequestedPlay;
    private long _pendingInitialSeekMs;
    private int _framesSinceLoad;

    private bool _draggingSlider;
    private bool _mouseDownOnSlider;
    private bool _suppressSliderValueChanged;
    private long _lastScrubSeekTick;

    // Accurate frame stepping tracker when paused (LibVLC NextFrame does not always bump mp.Time on MXF)
    private bool _useVirtualPausedMs;
    private long _virtualPausedMs;
    private long _lastKnownRealTimeMs;

    private bool _muted;
    private int _lastVolume = 80;

    private string _playlistItemId = "";
    private string _loadedPath = "";
    private long _totalDurationMs;
    private long _inFrame;
    private long _outFrame = -1;

    public string CurrentPlaylistItemId => _playlistItemId;
    public string LoadedPath => _loadedPath;
    public bool HasLoadedMedia => _currentMedia != null && !string.IsNullOrEmpty(_loadedPath);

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

        SeekSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(SeekSlider_ThumbDragStarted));
        SeekSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(SeekSlider_ThumbDragCompleted));

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _uiTimer.Tick += UiTimer_Tick;
    }

    private bool EnsurePlayerInitialized()
    {
        if (_disposed) return false;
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
                        "--avcodec-hw=none",
                        "--deinterlace=1",
                        "--deinterlace-mode=linear",
                        "--file-caching=350",
                        "--network-caching=600");
                }
            }

            if (_vlcDecodeBuffer == null)
            {
                _vlcDecodeBuffer = new byte[FrameByteSize];
                _frontFrameBuffer = new byte[FrameByteSize];
                _vlcBufferHandle = GCHandle.Alloc(_vlcDecodeBuffer, GCHandleType.Pinned);
                _vlcBufferPtr = _vlcBufferHandle.AddrOfPinnedObject();
            }

            if (_videoBitmap == null)
            {
                _videoBitmap = new WriteableBitmap(VideoWidth, VideoHeight, 96, 96, PixelFormats.Bgr32, null);
                VideoImage.Source = _videoBitmap;
            }

            _lockCb = OnVlcLock;
            _unlockCb = OnVlcUnlock;
            _displayCb = OnVlcDisplay;

            _player = new VlcMediaPlayer(_sharedLibVlc);
            _player.Volume = _lastVolume;
            _player.Mute = _muted;
            _player.SetVideoFormat("RV32", VideoWidth, VideoHeight, VideoStride);
            _player.SetVideoCallbacks(_lockCb, _unlockCb, _displayCb);

            _player.EncounteredError += (_, _) =>
            {
                int gen = Volatile.Read(ref _loadGeneration);
                Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || gen != Volatile.Read(ref _loadGeneration)) return;
                    StateHudBadge.Visibility = Visibility.Collapsed;
                    TcHudBadge.Visibility = Visibility.Collapsed;
                    PlaceholderIconText.Text = "⚠";
                    PlaceholderOverlay.Visibility = Visibility.Visible;
                    PlaceholderStatusText.Text = $"Medya oynatma hatası (dosya okunamadı veya erişim engellendi):\n{_loadedPath}";
                    SetFeedback("✖ Dosya oynatılamadı — 172.30.6.70 erişimini veya dosya biçimini kontrol edin.", isError: true);
                });
            };

            _player.EndReached += (_, _) =>
            {
                int gen = Volatile.Read(ref _loadGeneration);
                Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || gen != Volatile.Read(ref _loadGeneration)) return;
                    PlayPauseBtn.Content = "▶ Oynat";
                    StateHudText.Text = "■ BİTTİ";
                    _useVirtualPausedMs = false;
                });
            };

            return true;
        }
        catch (Exception ex)
        {
            PlaceholderIconText.Text = "⚠";
            PlaceholderOverlay.Visibility = Visibility.Visible;
            PlaceholderStatusText.Text = $"Oynatıcı başlatılamadı (LibVLC): {ex.Message}";
            SetFeedback($"LibVLC başlatma hatası: {ex.Message}", isError: true);
            return false;
        }
    }

    private IntPtr OnVlcLock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, _vlcBufferPtr);
        return IntPtr.Zero;
    }

    private void OnVlcUnlock(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        // Copy decoded RV32 frame into front buffer right after LibVLC finishes writing it
        if (_disposed || _vlcDecodeBuffer == null || _frontFrameBuffer == null) return;
        lock (_frameLock)
        {
            Buffer.BlockCopy(_vlcDecodeBuffer, 0, _frontFrameBuffer, 0, FrameByteSize);
        }
    }

    private void OnVlcDisplay(IntPtr opaque, IntPtr picture)
    {
        if (_disposed) return;

        int frames = Interlocked.Increment(ref _framesSinceLoad);
        Volatile.Write(ref _hasValidFrame, 1);

        // If clip opened with an existing In-Point, jump to it before showing any frame on screen
        long pendingSeek = Interlocked.Exchange(ref _pendingInitialSeekMs, 0);
        if (pendingSeek > 0)
        {
            int genSeek = Volatile.Read(ref _loadGeneration);
            ThreadPool.QueueUserWorkItem(_ => ApplyInitialSeekOffCallback(genSeek, pendingSeek));
            return; // Do NOT blit frame 0 before seek lands on Trim In!
        }

        // Suppress frame 0 flash if VLC hasn't reached requested Trim In yet
        long targetInMs = _inFrame * 40L;
        if (targetInMs > 120 && _player != null && _player.Time >= 0 && _player.Time < targetInMs - 500 && frames < 6)
        {
            return;
        }
        else if (_pendingPauseOnFirstFrame && !_userRequestedPlay && frames >= 2)
        {
            // Land cleanly on a real decoded video frame, then pause & restore audio mute state
            _pendingPauseOnFirstFrame = false;
            int genPause = Volatile.Read(ref _loadGeneration);
            ThreadPool.QueueUserWorkItem(_ => AutoPauseAfterCueOffCallback(genPause));
        }

        if (Interlocked.Exchange(ref _blitPending, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, BlitLatestFrameToUi);
        }
    }

    private void ApplyInitialSeekOffCallback(int gen, long targetMs)
    {
        if (_disposed || gen != Volatile.Read(ref _loadGeneration) || _player == null) return;
        try
        {
            long len = _player.Length;
            long clamped = len > 0 ? Math.Clamp(targetMs, 0, len) : targetMs;
            _player.Time = clamped;
            _virtualPausedMs = clamped;
            if (_pendingPauseOnFirstFrame && !_userRequestedPlay)
            {
                Thread.Sleep(180);
                if (gen == Volatile.Read(ref _loadGeneration) && !_userRequestedPlay && _player != null)
                {
                    _pendingPauseOnFirstFrame = false;
                    _player.SetPause(true);
                    _player.Mute = _muted;
                    _useVirtualPausedMs = true;
                    _virtualPausedMs = clamped;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed || gen != Volatile.Read(ref _loadGeneration)) return;
                        UpdateTimecodeUi(clamped);
                        PlayPauseBtn.Content = "▶ Oynat";
                        StateHudText.Text = "⏸ DURAKLATILDI";
                    });
                }
            }
            else
            {
                _player.Mute = _muted;
            }
        }
        catch { }
    }

    private void AutoPauseAfterCueOffCallback(int gen)
    {
        if (_disposed || gen != Volatile.Read(ref _loadGeneration) || _player == null || _userRequestedPlay) return;
        try
        {
            _player.SetPause(true);
            _player.Mute = _muted;
            long t = Math.Max(0, _player.Time);
            _virtualPausedMs = t;
            _useVirtualPausedMs = true;
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed || gen != Volatile.Read(ref _loadGeneration)) return;
                UpdateTimecodeUi(t);
                PlayPauseBtn.Content = "▶ Oynat";
                StateHudText.Text = "⏸ DURAKLATILDI";
            });
        }
        catch { }
    }

    private void BlitLatestFrameToUi()
    {
        Interlocked.Exchange(ref _blitPending, 0);
        if (_disposed || _videoBitmap == null || _frontFrameBuffer == null) return;

        try
        {
            _videoBitmap.Lock();
            try
            {
                lock (_frameLock)
                {
                    Marshal.Copy(_frontFrameBuffer, 0, _videoBitmap.BackBuffer, FrameByteSize);
                }
                _videoBitmap.AddDirtyRect(new Int32Rect(0, 0, VideoWidth, VideoHeight));
            }
            finally
            {
                _videoBitmap.Unlock();
            }

            if (PlaceholderOverlay.Visibility == Visibility.Visible)
                PlaceholderOverlay.Visibility = Visibility.Collapsed;
            if (StateHudBadge.Visibility != Visibility.Visible)
                StateHudBadge.Visibility = Visibility.Visible;
            if (TcHudBadge.Visibility != Visibility.Visible)
                TcHudBadge.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private void ClearVideoBitmap()
    {
        if (_videoBitmap == null || _frontFrameBuffer == null) return;
        try
        {
            lock (_frameLock)
            {
                Array.Clear(_frontFrameBuffer, 0, _frontFrameBuffer.Length);
            }
            _videoBitmap.Lock();
            try
            {
                Marshal.Copy(_frontFrameBuffer, 0, _videoBitmap.BackBuffer, FrameByteSize);
                _videoBitmap.AddDirtyRect(new Int32Rect(0, 0, VideoWidth, VideoHeight));
            }
            finally
            {
                _videoBitmap.Unlock();
            }
        }
        catch { }
    }

    public void ShowLoadingState(string title, string statusMessage)
    {
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "Klip hazırlanıyor..." : title;
        MetaText.Text = statusMessage;
        PlaceholderIconText.Text = "⏳";
        PlaceholderOverlay.Visibility = Visibility.Visible;
        PlaceholderStatusText.Text = statusMessage;
        StateHudBadge.Visibility = Visibility.Collapsed;
        TcHudBadge.Visibility = Visibility.Collapsed;
        StatusFeedbackText.Text = "";
    }

    public void LoadClip(string title, string playablePath, string playlistItemId, long existingInFrame, long existingOutFrame, long expectedDurationFrames = 0, bool autoPlay = false, string? sourceLabel = null)
    {
        if (_disposed) return;

        int gen = Interlocked.Increment(ref _loadGeneration);
        _playlistItemId = playlistItemId ?? "";
        _loadedPath = playablePath ?? "";
        _inFrame = Math.Max(0, existingInFrame);
        _outFrame = existingOutFrame > 0 ? existingOutFrame : -1;
        _totalDurationMs = expectedDurationFrames > 0 ? expectedDurationFrames * 40L : 0L;
        _useVirtualPausedMs = false;
        _virtualPausedMs = _inFrame * 40L;
        _lastKnownRealTimeMs = 0;
        _framesSinceLoad = 0;
        Volatile.Write(ref _hasValidFrame, 0);
        _userRequestedPlay = autoPlay;
        _pendingPauseOnFirstFrame = !autoPlay;
        Interlocked.Exchange(ref _pendingInitialSeekMs, _inFrame > 0 ? _inFrame * 40L : 0L);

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
        UpdateTimecodeUi(_inFrame * 40L);

        if (string.IsNullOrWhiteSpace(_loadedPath))
        {
            StopPlayback();
            PlaceholderIconText.Text = "⚠";
            PlaceholderOverlay.Visibility = Visibility.Visible;
            PlaceholderStatusText.Text = "Bu klip 172.30.6.70 Yayın Arşivi veya TV MAM alanında bulunamadı.";
            return;
        }

        if (!EnsurePlayerInitialized() || _player == null || _sharedLibVlc == null) return;

        PlaceholderIconText.Text = "⏳";
        PlaceholderOverlay.Visibility = Visibility.Visible;
        PlaceholderStatusText.Text = $"Klip açılıyor...\n{Path.GetFileName(_loadedPath)}";
        StateHudBadge.Visibility = Visibility.Collapsed;
        TcHudBadge.Visibility = Visibility.Collapsed;
        PlayPauseBtn.Content = autoPlay ? "⏸ Duraklat" : "▶ Oynat";

        string targetPath = _loadedPath;
        _ = Task.Run(async () =>
        {
            // Verify SMB accessibility off UI thread (never stall UI!)
            bool exists = false;
            try { exists = File.Exists(targetPath); } catch { }

            if (gen != Volatile.Read(ref _loadGeneration) || _disposed) return;
            if (!exists)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen != Volatile.Read(ref _loadGeneration) || _disposed) return;
                    StopPlayback();
                    PlaceholderIconText.Text = "⚠";
                    PlaceholderOverlay.Visibility = Visibility.Visible;
                    PlaceholderStatusText.Text = $"Dosyaya erişilemedi:\n{targetPath}\n(172.30.6.70 ağ paylaşım erişimini kontrol edin)";
                    SetFeedback("✖ Dosyaya erişilemedi (172.30.6.70).", isError: true);
                });
                return;
            }

            await _opLock.WaitAsync();
            try
            {
                if (gen != Volatile.Read(ref _loadGeneration) || _disposed || _player == null || _sharedLibVlc == null)
                    return;

                try
                {
                    if (_player.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering)
                        _player.Stop();
                }
                catch { }

                try { _currentMedia?.Dispose(); } catch { }
                _currentMedia = null;

                // FromType.FromPath uses native Windows UNC path directly (\\172.30.6.70\...)
                var media = new Media(_sharedLibVlc, targetPath, FromType.FromPath);
                if (_inFrame > 0)
                {
                    double startSec = _inFrame / 25.0;
                    media.AddOption($":start-time={startSec.ToString("F3", CultureInfo.InvariantCulture)}");
                    // Native :start-time seeks directly before decoding frame 0 -> no post-play seek flash needed!
                    Interlocked.Exchange(ref _pendingInitialSeekMs, 0);
                }
                _currentMedia = media;
                _player.Media = media;
                // Temporarily mute while cueing first frame when autoPlay==false (no audio blip!)
                _player.Mute = !autoPlay || _muted;
                _player.Volume = _lastVolume;

                bool started = _player.Play(media);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen != Volatile.Read(ref _loadGeneration) || _disposed) return;
                    if (started)
                    {
                        _uiTimer.Start();
                        StateHudText.Text = autoPlay ? "▶ OYNUYOR" : "⏸ HAZIR";
                        PlayPauseBtn.Content = autoPlay ? "⏸ Duraklat" : "▶ Oynat";
                    }
                    else
                    {
                        PlaceholderIconText.Text = "⚠";
                        PlaceholderOverlay.Visibility = Visibility.Visible;
                        PlaceholderStatusText.Text = $"LibVLC oynatmayı başlatamadı:\n{targetPath}";
                    }
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen != Volatile.Read(ref _loadGeneration) || _disposed) return;
                    PlaceholderIconText.Text = "⚠";
                    PlaceholderOverlay.Visibility = Visibility.Visible;
                    PlaceholderStatusText.Text = $"Medya açılamadı: {ex.Message}";
                    SetFeedback($"Hata: {ex.Message}", isError: true);
                });
            }
            finally
            {
                _opLock.Release();
            }
        });
    }

    public void StopPlayback()
    {
        _uiTimer.Stop();
        _pendingPauseOnFirstFrame = false;
        _userRequestedPlay = false;
        _useVirtualPausedMs = false;
        _virtualPausedMs = 0;
        PlayPauseBtn.Content = "▶ Oynat";
        StateHudText.Text = "■ DURDU";

        var player = _player;
        if (player == null) return;

        // NEVER call _player.Stop() synchronously on WPF UI thread (prevents LibVLC deadlock!)
        _ = Task.Run(async () =>
        {
            await _opLock.WaitAsync();
            try
            {
                if (player.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering)
                    player.Stop();
            }
            catch { }
            finally
            {
                _opLock.Release();
            }
        });
    }

    public void PausePlayback()
    {
        _pendingPauseOnFirstFrame = false;
        _userRequestedPlay = false;
        PlayPauseBtn.Content = "▶ Oynat";
        StateHudText.Text = "⏸ DURAKLATILDI";

        var player = _player;
        if (player == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (player.IsPlaying)
                {
                    long t = Math.Max(0, player.Time);
                    _virtualPausedMs = t;
                    _useVirtualPausedMs = true;
                    player.SetPause(true);
                }
            }
            catch { }
        });
    }

    // Pure-WPF WriteableBitmap needs zero HWND rebinding across Dock / Floating / Fullscreen!
    public void RebindVideoSurface() { }

    public void SetFeedback(string message, bool isError = false)
    {
        StatusFeedbackText.Text = message;
        var res = Application.Current.Resources;
        StatusFeedbackText.Foreground = (Brush)res[isError ? "StatusErrFg" : "StatusOkFg"];
    }

    public void DisposePlayer()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _loadGeneration);
        _uiTimer.Stop();

        var player = _player;
        var media = _currentMedia;
        _player = null;
        _currentMedia = null;

        try
        {
            // Stop & dispose off UI thread with short wait so app shutdown is clean and never hangs
            var t = Task.Run(() =>
            {
                try { player?.Stop(); } catch { }
                try { player?.Dispose(); } catch { }
                try { media?.Dispose(); } catch { }
            });
            t.Wait(TimeSpan.FromMilliseconds(1200));
        }
        catch { }

        if (_vlcBufferHandle.IsAllocated)
        {
            try { _vlcBufferHandle.Free(); } catch { }
        }
        _vlcBufferPtr = IntPtr.Zero;
        _vlcDecodeBuffer = null;
        _frontFrameBuffer = null;
    }

    private long GetEffectiveTimeMs()
    {
        if (_useVirtualPausedMs) return Math.Max(0, _virtualPausedMs);
        if (_player != null)
        {
            long t = _player.Time;
            if (t >= 0) return t;
        }
        return Math.Max(0, _lastKnownRealTimeMs);
    }

    private void UpdateTimecodeUi(long ms)
    {
        long clamped = _totalDurationMs > 0 ? Math.Clamp(ms, 0, _totalDurationMs) : Math.Max(0, ms);
        long curFrame = MsToFrames(clamped);
        string tc = FramesToDotTc(curFrame);

        CurrentTcText.Text = tc;
        CurrentFrameText.Text = $" (Kare: {curFrame:N0})";
        TcHudText.Text = tc;
        TotalTcText.Text = "/ " + FramesToDotTc(MsToFrames(_totalDurationMs));

        if (!_draggingSlider && !_mouseDownOnSlider && _totalDurationMs > 0)
        {
            _suppressSliderValueChanged = true;
            try
            {
                if (Math.Abs(SeekSlider.Maximum - _totalDurationMs) > 1)
                    SeekSlider.Maximum = _totalDurationMs;
                SeekSlider.Value = clamped;
            }
            finally
            {
                _suppressSliderValueChanged = false;
            }
        }
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_disposed || _player == null) return;

        long len = _player.Length;
        if (len > 0 && len != _totalDurationMs)
        {
            _totalDurationMs = len;
            UpdateTrimDisplays();
        }

        var state = _player.State;
        bool isPlaying = state == VLCState.Playing;
        long realTime = _player.Time;
        if (realTime >= 0) _lastKnownRealTimeMs = realTime;

        // When playing normally, live VLC clock takes over from virtual paused time
        if (isPlaying && !_pendingPauseOnFirstFrame && realTime >= 0)
        {
            _useVirtualPausedMs = false;
        }

        long displayMs = GetEffectiveTimeMs();
        UpdateTimecodeUi(displayMs);

        if (!_pendingPauseOnFirstFrame)
        {
            PlayPauseBtn.Content = isPlaying ? "⏸ Duraklat" : "▶ Oynat";
            StateHudText.Text = state switch
            {
                VLCState.Playing => "▶ OYNUYOR",
                VLCState.Paused => "⏸ DURAKLATILDI",
                VLCState.Opening or VLCState.Buffering => "⏳ YÜKLENİYOR",
                VLCState.Ended => "■ BİTTİ",
                _ => "■ DURDU"
            };
        }
    }

    private void TogglePlayPause()
    {
        if (_player == null || _currentMedia == null) return;

        _pendingPauseOnFirstFrame = false;
        var state = _player.State;

        if (state == VLCState.Playing)
        {
            _userRequestedPlay = false;
            long t = Math.Max(0, _player.Time);
            _virtualPausedMs = t;
            _useVirtualPausedMs = true;
            PlayPauseBtn.Content = "▶ Oynat";
            StateHudText.Text = "⏸ DURAKLATILDI";
            var p = _player;
            ThreadPool.QueueUserWorkItem(_ => { try { p.SetPause(true); } catch { } });
        }
        else
        {
            _userRequestedPlay = true;
            _useVirtualPausedMs = false;
            PlayPauseBtn.Content = "⏸ Duraklat";
            StateHudText.Text = "▶ OYNUYOR";
            _uiTimer.Start();

            var p = _player;
            var m = _currentMedia;
            bool mute = _muted;
            int vol = _lastVolume;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    p.Mute = mute;
                    p.Volume = vol;
                    if (p.State is VLCState.Ended or VLCState.Stopped or VLCState.NothingSpecial or VLCState.Error)
                        p.Play(m);
                    else
                        p.SetPause(false);
                }
                catch { }
            });
        }
    }

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void VideoSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 2)
        {
            FullscreenRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (HasLoadedMedia)
        {
            TogglePlayPause();
            e.Handled = true;
        }
    }

    private void ClipPlayerPanel_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!HasLoadedMedia) return;
        if (e.Key == Key.Space)
        {
            TogglePlayPause();
            e.Handled = true;
        }
        else if (e.Key == Key.Left)
        {
            StepByMs((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1000 : -40);
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            StepByMs((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1000 : 40);
            e.Handled = true;
        }
    }

    private void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        ClearVideoBitmap();
        UpdateTimecodeUi(0);
        if (HasLoadedMedia)
        {
            PlaceholderIconText.Text = "⏹";
            PlaceholderOverlay.Visibility = Visibility.Visible;
            PlaceholderStatusText.Text = $"Durduruldu — tekrar başlatmak için ▶ Oynat'a basın\n{Path.GetFileName(_loadedPath)}";
        }
    }

    private void StepBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && long.TryParse(btn.Tag?.ToString(), out long deltaMs))
            StepByMs(deltaMs);
    }

    private void StepByMs(long deltaMs)
    {
        if (_player == null || _currentMedia == null) return;

        long cur = GetEffectiveTimeMs();
        long max = _totalDurationMs > 0 ? _totalDurationMs : long.MaxValue;

        // Forward 1 frame: pause + LibVLC native NextFrame() + track exact +40ms virtual timecode!
        if (deltaMs == 40)
        {
            _pendingPauseOnFirstFrame = false;
            _userRequestedPlay = false;
            long next = Math.Clamp(cur + 40, 0, max);
            _virtualPausedMs = next;
            _useVirtualPausedMs = true;
            UpdateTimecodeUi(next);
            PlayPauseBtn.Content = "▶ Oynat";
            StateHudText.Text = "⏸ DURAKLATILDI";

            var p = _player;
            var m = _currentMedia;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (p.State is VLCState.Stopped or VLCState.Ended or VLCState.NothingSpecial)
                    {
                        p.Mute = true;
                        p.Play(m);
                        Thread.Sleep(250);
                        p.SetPause(true);
                        p.Mute = _muted;
                    }
                    else if (p.IsPlaying)
                    {
                        p.SetPause(true);
                        Thread.Sleep(30);
                    }
                    p.NextFrame();
                }
                catch { }
            });
            return;
        }

        long target = Math.Clamp(cur + deltaMs, 0, max);
        SeekToMs(target, pauseAfterIfStopped: true);
    }

    private void SeekToMs(long targetMs, bool pauseAfterIfStopped = false)
    {
        if (_player == null || _currentMedia == null) return;

        long max = _totalDurationMs > 0 ? _totalDurationMs : long.MaxValue;
        long clamped = Math.Clamp(targetMs, 0, max);

        if (_player.State != VLCState.Playing || _useVirtualPausedMs)
        {
            _virtualPausedMs = clamped;
            _useVirtualPausedMs = true;
        }

        UpdateTimecodeUi(clamped);

        var p = _player;
        var m = _currentMedia;
        bool shouldPlayPaused = pauseAfterIfStopped;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (p.State is VLCState.Stopped or VLCState.Ended or VLCState.NothingSpecial)
                {
                    _pendingPauseOnFirstFrame = shouldPlayPaused;
                    _userRequestedPlay = !shouldPlayPaused;
                    Interlocked.Exchange(ref _pendingInitialSeekMs, clamped);
                    p.Mute = shouldPlayPaused || _muted;
                    p.Play(m);
                    Dispatcher.BeginInvoke(() => _uiTimer.Start());
                }
                else
                {
                    p.Time = clamped;
                }
            }
            catch { }
        });
    }

    private void SeekSlider_ThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        _draggingSlider = true;
    }

    private void SeekSlider_ThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _draggingSlider = false;
        _mouseDownOnSlider = false;
        if (_player != null && _totalDurationMs > 0)
            SeekToMs((long)SeekSlider.Value, pauseAfterIfStopped: true);
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _mouseDownOnSlider = true;
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDown = _mouseDownOnSlider;
        _mouseDownOnSlider = false;
        if (wasDown && !_draggingSlider && _player != null && _totalDurationMs > 0)
        {
            SeekToMs((long)SeekSlider.Value, pauseAfterIfStopped: true);
        }
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderValueChanged || _player == null || _totalDurationMs <= 0) return;

        if (_draggingSlider || _mouseDownOnSlider)
        {
            long ms = (long)SeekSlider.Value;
            long f = MsToFrames(ms);
            string tc = FramesToDotTc(f);
            CurrentTcText.Text = tc;
            CurrentFrameText.Text = $" (Kare: {f:N0})";
            TcHudText.Text = tc;

            // Throttle live scrubbing seeks to max ~8/sec so LibVLC MXF demuxer never stalls!
            long now = Environment.TickCount64;
            if (now - _lastScrubSeekTick >= 125)
            {
                _lastScrubSeekTick = now;
                if (_player.State is VLCState.Playing or VLCState.Paused)
                {
                    _virtualPausedMs = ms;
                    if (_player.State == VLCState.Paused) _useVirtualPausedMs = true;
                    var p = _player;
                    ThreadPool.QueueUserWorkItem(_ => { try { p.Time = ms; } catch { } });
                }
            }
        }
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        if (_player != null)
        {
            var p = _player;
            bool m = _muted;
            ThreadPool.QueueUserWorkItem(_ => { try { p.Mute = m; } catch { } });
        }
        MuteBtn.Content = _muted ? "🔇" : "🔊";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _lastVolume = (int)Math.Round(VolumeSlider.Value);
        if (_player != null)
        {
            var p = _player;
            int v = _lastVolume;
            ThreadPool.QueueUserWorkItem(_ => { try { p.Volume = v; } catch { } });
        }
    }

    private void MarkInBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!HasLoadedMedia) return;
        long curFrame = MsToFrames(GetEffectiveTimeMs());
        _inFrame = curFrame;
        if (_outFrame > 0 && _outFrame <= _inFrame)
            _outFrame = -1;
        UpdateTrimDisplays();
        SetFeedback($"✓ Trim Giriş işaretlendi: {FramesToDotTc(_inFrame)} (Kare {_inFrame})");
    }

    private void MarkOutBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!HasLoadedMedia) return;
        long curFrame = MsToFrames(GetEffectiveTimeMs());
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
        if (!HasLoadedMedia) return;
        SeekToMs(_inFrame * 40L, pauseAfterIfStopped: true);
    }

    private void JumpToOutBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!HasLoadedMedia || _outFrame <= 0) return;
        SeekToMs(_outFrame * 40L, pauseAfterIfStopped: true);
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

        // Update visual trim range bar beneath SeekSlider
        if (totalFrames > 0)
        {
            double inFrac = Math.Clamp(_inFrame / (double)totalFrames, 0.0, 1.0);
            double outFrac = _outFrame > 0 ? Math.Clamp(_outFrame / (double)totalFrames, inFrac, 1.0) : 1.0;
            double activeFrac = Math.Max(0.005, outFrac - inFrac);
            double rightFrac = Math.Max(0.0, 1.0 - inFrac - activeFrac);

            TrimBarLeftCol.Width = new GridLength(inFrac, GridUnitType.Star);
            TrimBarActiveCol.Width = new GridLength(activeFrac, GridUnitType.Star);
            TrimBarRightCol.Width = new GridLength(rightFrac, GridUnitType.Star);
        }
        else
        {
            TrimBarLeftCol.Width = new GridLength(0, GridUnitType.Star);
            TrimBarActiveCol.Width = new GridLength(1, GridUnitType.Star);
            TrimBarRightCol.Width = new GridLength(0, GridUnitType.Star);
        }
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
