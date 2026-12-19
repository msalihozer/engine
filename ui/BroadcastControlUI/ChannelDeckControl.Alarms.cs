using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BroadcastControlUI.Models;

namespace BroadcastControlUI;

public partial class ChannelDeckControl
{
    public bool HasActiveAlarm => !string.IsNullOrEmpty(_currentAlarmCode);

    public void ApplyExternalAlarmSound(bool enabled)
    {
        _settings.AlarmSoundEnabled = enabled;
        _settings.Save();
        if (!enabled) StopActiveAlarmSound();
        RefreshAlarmSoundButtons();
    }
    private DispatcherTimer? _alarmFlashTimer;
    private bool _alarmFlashPhase;
    private string _currentAlarmCode = "";
    private bool _alarmAcknowledged;
    private DateTime _alarmStartedUtc = DateTime.MinValue;
    private DateTime _lastAlarmBeepUtc = DateTime.MinValue;
    private int _alarmEscalationLevel = 1;
    private int _alarmBeepInFlight;
    private readonly object _alarmPlayerLock = new();
    private SoundPlayer? _activeAlarmPlayer;
    private bool _hasEverConnected;
    private long _lastKnownAutoSkipCount = -1;
    private DateTime _autoSkipBannerUntilUtc = DateTime.MinValue;
    private string _autoSkipBannerText = "";

    private static readonly SolidColorBrush AlarmCritOnBrush = new(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush AlarmCritOffBrush = new(Color.FromRgb(127, 29, 29));
    private static readonly SolidColorBrush AlarmCritAckBrush = new(Color.FromRgb(153, 27, 27));
    private static readonly SolidColorBrush AlarmWarnOnBrush = new(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush AlarmWarnOffBrush = new(Color.FromRgb(120, 53, 15));
    private static readonly SolidColorBrush AlarmWarnAckBrush = new(Color.FromRgb(146, 64, 14));

    private void InitializeBroadcastAlarmSystem()
    {
        _alarmFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(480) };
        _alarmFlashTimer.Tick += AlarmFlashTimer_Tick;
        RefreshAlarmSoundButtons();
    }

    private void ShutdownBroadcastAlarmSystem()
    {
        _alarmFlashTimer?.Stop();
        StopActiveAlarmSound();
    }

    private void StopActiveAlarmSound()
    {
        lock (_alarmPlayerLock)
        {
            try { _activeAlarmPlayer?.Stop(); } catch { }
        }
    }

    private void RefreshAlarmSoundButtons()
    {
        bool on = _settings.AlarmSoundEnabled;
        if (BtnTopAlarmSound != null)
        {
            BtnTopAlarmSound.Content = on ? "🔊 Alarm Sesi" : "🔇 Ses Kapalı";
            BtnTopAlarmSound.Background = on
                ? new SolidColorBrush(Color.FromRgb(21, 128, 61))
                : new SolidColorBrush(Color.FromRgb(100, 116, 139));
            BtnTopAlarmSound.Foreground = Brushes.White;
            BtnTopAlarmSound.BorderBrush = on
                ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
                : new SolidColorBrush(Color.FromRgb(148, 163, 184));
        }
        if (BtnBannerAlarmSound != null)
        {
            BtnBannerAlarmSound.Content = on ? "🔊 Ses: AÇIK" : "🔇 Ses: KAPALI";
        }
    }

    private void ToggleAlarmSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlarmSoundEnabled = !_settings.AlarmSoundEnabled;
        _settings.Save();
        RefreshAlarmSoundButtons();
        _ctrlLog.Info("Alarm", _settings.AlarmSoundEnabled ? "MCR sesli alarm uyarısı AÇILDI (kademeli artan ses)." : "MCR sesli alarm uyarısı KAPATILDI.");
        if (_settings.AlarmSoundEnabled)
        {
            TriggerAlarmBeepAsync(isRecovery: true, escalationLevel: 1, gain: 0.28);
        }
        else
        {
            StopActiveAlarmSound();
        }
    }

    private void TestEscalatingAlarmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Interlocked.CompareExchange(ref _alarmBeepInFlight, 1, 0) != 0)
            return;

        _ctrlLog.Info("Alarm", "Kademeli artan alarm sesi testi başlatıldı (S1 %22 → S3 %62 → S5 %100).");
        _ = Task.Run(() =>
        {
            try
            {
                PlayEscalationWaveSync(level: 1, gain: 0.22, isRecovery: false);
                Thread.Sleep(240);
                PlayEscalationWaveSync(level: 3, gain: 0.62, isRecovery: false);
                Thread.Sleep(220);
                PlayEscalationWaveSync(level: 5, gain: 1.00, isRecovery: false);
            }
            finally
            {
                Interlocked.Exchange(ref _alarmBeepInFlight, 0);
            }
        });
    }

    private void AckBroadcastAlarmBtn_Click(object sender, RoutedEventArgs e)
    {
        _alarmAcknowledged = true;
        StopActiveAlarmSound();
        if (_currentAlarmCode == "AUTO_SKIP_NOTICE")
        {
            _autoSkipBannerUntilUtc = DateTime.MinValue;
            ClearBroadcastAlarmBanner();
            return;
        }
        BtnAckBroadcastAlarm.Content = "✓ Onaylandı (Sessiz)";
        if (_alarmFlashTimer != null) _alarmFlashTimer.Interval = TimeSpan.FromMilliseconds(480);
        UpdateAlarmBadgeText();
        BroadcastAlarmBanner.Background = IsWarningSeverityAlarm(_currentAlarmCode) ? AlarmWarnAckBrush : AlarmCritAckBrush;
        _ctrlLog.Info("Alarm", $"Operatör alarmı onayladı/susturdu: {_currentAlarmCode} (Seviye {_alarmEscalationLevel})");
    }

    private static bool IsWarningSeverityAlarm(string code) =>
        code is "AUDIO_SILENCE" or "AUTO_SKIP_NOTICE";

    private (int Level, double Gain, double RepeatSec, int FlashMs) ComputeAlarmEscalation()
    {
        if (_currentAlarmCode == "AUTO_SKIP_NOTICE")
            return (1, 0.30, 6.0, 500);

        double elapsed = _alarmStartedUtc == DateTime.MinValue
            ? 0.0
            : Math.Max(0.0, (DateTime.UtcNow - _alarmStartedUtc).TotalSeconds);

        bool warn = IsWarningSeverityAlarm(_currentAlarmCode);
        if (warn)
        {
            // Warning alarms (e.g. AUDIO_SILENCE) ramp smoothly from 20% to 68% (capped at Level 3)
            double gain = Math.Clamp(0.20 + (elapsed / 24.0) * 0.48, 0.20, 0.68);
            if (elapsed < 7.0) return (1, gain, 3.2, 500);
            if (elapsed < 16.0) return (2, gain, 2.5, 380);
            return (3, gain, 2.0, 300);
        }

        // Critical broadcast alarms escalate smoothly from 20% (Level 1) to 100% (Level 5)
        double critGain = Math.Clamp(0.20 + (elapsed / 36.0) * 0.80, 0.20, 1.00);
        if (elapsed < 6.0) return (1, critGain, 3.2, 500);
        if (elapsed < 13.0) return (2, critGain, 2.5, 380);
        if (elapsed < 22.0) return (3, critGain, 1.9, 280);
        if (elapsed < 32.0) return (4, critGain, 1.4, 200);
        return (5, critGain, 1.0, 150);
    }

    private void UpdateAlarmBadgeText()
    {
        string baseLabel = _currentAlarmCode switch
        {
            "AUTO_SKIP_NOTICE" => "⚡ OTO KURTARMA",
            "AUDIO_SILENCE" => "🔇 SES ALARMI",
            "FAILSAFE_LOOP" => "🚨 ACİL INTRO",
            _ => "🚨 YAYIN ALARMI"
        };

        if (_alarmAcknowledged)
        {
            BroadcastAlarmBadgeText.Text = $"{baseLabel} • ONAYLI";
            return;
        }

        if (_currentAlarmCode == "AUTO_SKIP_NOTICE")
        {
            BroadcastAlarmBadgeText.Text = baseLabel;
            return;
        }

        var esc = ComputeAlarmEscalation();
        int pct = (int)Math.Round(esc.Gain * 100.0);
        BroadcastAlarmBadgeText.Text = $"{baseLabel} • S{esc.Level} %{pct}";
    }

    private void UpdateBroadcastAlarmOffline()
    {
        if (!_hasEverConnected) return;
        string detail = !string.IsNullOrWhiteSpace(_reconnectStatusDetail)
            ? _reconnectStatusDetail
            : $"Hedef: {ActiveEngineHost}:{ActiveEnginePort} — Motor bağlantısı otomatik yeniden kuruluyor...";
        ApplyActiveBroadcastAlarm(
            "ENGINE_OFFLINE",
            _isOnBackupEngine
                ? $"YEDEK YAYIN MOTORU ({ActiveEngineHost}) BAĞLANTISI KOPTU!"
                : $"YAYIN MOTORU ({_settings.EngineHost}) BAĞLANTISI KOPTU!",
            detail);
    }

    // 3-Warning Escalation -> Automatic Skip if Operator Does Not Respond (ACK)
    private const double FaultTriggerThresholdSec = 10.0;
    private const double WarningStepIntervalSec = 8.0;
    private int _unackWarningCount;
    private DateTime _lastWarningStepUtc = DateTime.MinValue;
    private string _autoSkipSentForItemId = "";
    private bool _autoSkipCommandInFlight;

    private void UpdateBroadcastAlarmState(EngineStatusDto st)
    {
        _hasEverConnected = true;

        // Detect new automatic self-healing clip skip event
        if (_lastKnownAutoSkipCount < 0)
        {
            _lastKnownAutoSkipCount = st.AutoSkipCount;
        }
        else if (st.AutoSkipCount > _lastKnownAutoSkipCount)
        {
            long delta = st.AutoSkipCount - _lastKnownAutoSkipCount;
            _lastKnownAutoSkipCount = st.AutoSkipCount;
            _autoSkipBannerUntilUtc = DateTime.UtcNow.AddSeconds(20);
            string nowClip = string.IsNullOrWhiteSpace(st.ActiveItemTitle) ? st.ActiveSource : st.ActiveItemTitle;
            _autoSkipBannerText = $"OTOMATİK KURTARMA: Sorunlu klip atlandı (+{delta}) → Şimdi yayında: {nowClip}";
            _ctrlLog.Error("Watchdog", _autoSkipBannerText);
            RefreshVisibleLogs();
        }
        else if (st.AutoSkipCount < _lastKnownAutoSkipCount)
        {
            _lastKnownAutoSkipCount = st.AutoSkipCount;
        }

        string clipCtx = string.IsNullOrWhiteSpace(st.ActiveItemTitle) ? st.ActiveSource : st.ActiveItemTitle;
        bool ajaMode = st.Hardware?.BackendName?.Contains("AJA", StringComparison.OrdinalIgnoreCase) == true;

        // Priority-ordered critical broadcast alarms (10s threshold -> 3 unacknowledged warnings -> Auto-Skip!)
        bool blackTriggered = st.BlackScreenSec >= FaultTriggerThresholdSec || (st.BlackAlarmActive && st.BlackScreenSec >= FaultTriggerThresholdSec);
        bool freezeSilentTriggered = st.FreezeFrameSec >= FaultTriggerThresholdSec && (st.SilenceAlarmActive || st.AudioSilenceSec >= 3.0);

        if (st.DecodeStallAlarmActive)
        {
            string warnLabel = EvaluateThreeWarningAutoSkip("DECODE_STALL", st.ActiveItemId, clipCtx);
            ApplyActiveBroadcastAlarm(
                "DECODE_STALL",
                $"DEKODER KİLİTLENDİ ({st.DecodeStallSec:F1} sn) {warnLabel}",
                $"Klip: {clipCtx} | Buffer: {st.PlayoutBufferDepth}/{st.PlayoutBufferCapacity} | Underrun: {st.UnderrunFrames}");
        }
        else if (blackTriggered)
        {
            string warnLabel = EvaluateThreeWarningAutoSkip("BLACK_SCREEN", st.ActiveItemId, clipCtx);
            ApplyActiveBroadcastAlarm(
                "BLACK_SCREEN",
                $"YAYINDA SİYAH EKRAN ({st.BlackScreenSec:F1} sn) {warnLabel}",
                $"Klip: {clipCtx} | PGM TC: {st.ProgramTc}");
        }
        else if (freezeSilentTriggered)
        {
            string warnLabel = EvaluateThreeWarningAutoSkip("FREEZE_FRAME", st.ActiveItemId, clipCtx);
            ApplyActiveBroadcastAlarm(
                "FREEZE_FRAME",
                $"EKRAN DONMASI + SESSİZLİK ({st.FreezeFrameSec:F1} sn) {warnLabel}",
                $"Klip: {clipCtx} | PGM TC: {st.ProgramTc}");
        }
        else if (st.FreezeAlarmActive)
        {
            ApplyActiveBroadcastAlarm(
                "FREEZE_FRAME",
                $"SABİT GÖRÜNTÜ UYARISI ({st.FreezeFrameSec:F0} sn, ses aktif — otomatik atlama yapılmaz)",
                $"Klip: {clipCtx} | PGM TC: {st.ProgramTc}");
        }
        else if (st.FailsafeLoopActive || st.EmergencySlate)
        {
            ApplyActiveBroadcastAlarm(
                "FAILSAFE_LOOP",
                "ACİL DOLGU (SEMERKAND INTRO) YAYINDA!",
                $"Kaynak: {st.ActiveSource} | Müdahale bekleniyor — Yeni klip başlatınca otomatik çıkar.");
        }
        else if (st.SilenceAlarmActive)
        {
            ApplyActiveBroadcastAlarm(
                "AUDIO_SILENCE",
                $"YAYIN SESİ KESİLDİ / SESSİZLİK ({st.AudioSilenceSec:F1} sn)",
                $"Klip: {clipCtx} | PGM TC: {st.ProgramTc}");
        }
        else if (ajaMode && st.Hardware != null && !st.Hardware.GenlockLocked)
        {
            ApplyActiveBroadcastAlarm(
                "GENLOCK_UNLOCK",
                "AJA REFERANS (GENLOCK) KİLİDİ KOPTU!",
                $"Kaynak: {st.Hardware.ReferenceSourceActive} | Cihaz: {st.Hardware.DeviceName}");
        }
        else if (DateTime.UtcNow < _autoSkipBannerUntilUtc && !string.IsNullOrWhiteSpace(_autoSkipBannerText))
        {
            ApplyActiveBroadcastAlarm(
                "AUTO_SKIP_NOTICE",
                _autoSkipBannerText,
                $"Toplam otomatik kurtarma: {st.AutoSkipCount} | Onaylamak için ACK'ya tıklayın.");
        }
        else
        {
            ClearBroadcastAlarmBanner();
        }
    }

    private void ApplyActiveBroadcastAlarm(string code, string title, string detail)
    {
        bool isNewStage = !string.Equals(_currentAlarmCode, code, StringComparison.Ordinal);
        if (isNewStage)
        {
            bool wasAlreadyAlarming = !string.IsNullOrEmpty(_currentAlarmCode) && _currentAlarmCode != "AUTO_SKIP_NOTICE";
            _currentAlarmCode = code;
            _alarmAcknowledged = false;
            _alarmFlashPhase = true;
            _lastAlarmBeepUtc = DateTime.MinValue;
            // Preserve escalation ramp if alarm worsens from one fault into another (e.g. SILENCE -> BLACK_SCREEN)
            if (!wasAlreadyAlarming || _alarmStartedUtc == DateTime.MinValue || code == "AUTO_SKIP_NOTICE")
            {
                _alarmStartedUtc = DateTime.UtcNow;
                _alarmEscalationLevel = 1;
            }
            BtnAckBroadcastAlarm.Content = "🔇 Sesi Sustur / Onayla (ACK)";
            _ctrlLog.Error("Alarm", $"[{code}] {title} ({detail})");
            RefreshVisibleLogs();
        }

        UpdateAlarmBadgeText();
        BroadcastAlarmTitleText.Text = title;
        BroadcastAlarmDetailText.Text = detail;

        if (BroadcastAlarmBanner.Visibility != Visibility.Visible)
        {
            BroadcastAlarmBanner.Visibility = Visibility.Visible;
        }

        if (_alarmFlashTimer != null && !_alarmFlashTimer.IsEnabled)
        {
            _alarmFlashTimer.Interval = TimeSpan.FromMilliseconds(500);
            _alarmFlashTimer.Start();
        }

        if (isNewStage)
        {
            UpdateAlarmBannerVisual();
            if (_settings.AlarmSoundEnabled)
            {
                var esc = ComputeAlarmEscalation();
                _alarmEscalationLevel = esc.Level;
                _lastAlarmBeepUtc = DateTime.UtcNow;
                TriggerAlarmBeepAsync(
                    isRecovery: code == "AUTO_SKIP_NOTICE",
                    escalationLevel: esc.Level,
                    gain: esc.Gain);
            }
        }
    }

    private void ClearBroadcastAlarmBanner()
    {
        if (string.IsNullOrEmpty(_currentAlarmCode) && BroadcastAlarmBanner.Visibility == Visibility.Collapsed)
            return;

        if (!string.IsNullOrEmpty(_currentAlarmCode))
        {
            _ctrlLog.Info("Alarm", $"Alarm normale döndü: {_currentAlarmCode}");
        }
        _currentAlarmCode = "";
        _alarmAcknowledged = false;
        _alarmStartedUtc = DateTime.MinValue;
        _alarmEscalationLevel = 1;
        _unackWarningCount = 0;
        _lastWarningStepUtc = DateTime.MinValue;
        _autoSkipSentForItemId = "";
        _alarmFlashTimer?.Stop();
        StopActiveAlarmSound();
        BroadcastAlarmBanner.Visibility = Visibility.Collapsed;
    }

    private string EvaluateThreeWarningAutoSkip(string faultCode, string activeItemId, string clipCtx)
    {
        if (_alarmAcknowledged)
            return "— Operatör onayladı (otomatik geçiş iptal)";

        var now = DateTime.UtcNow;
        if (_unackWarningCount == 0)
        {
            _unackWarningCount = 1;
            _lastWarningStepUtc = now;
            _ctrlLog.Warn("Watchdog", $"[{faultCode}] UYARI 1/3: {clipCtx} — 3 uyarıya dönüş gelmezse sonraki klibe geçilecek.");
            return "— [UYARI 1/3] Dönüş bekleniyor";
        }

        double sinceLast = (now - _lastWarningStepUtc).TotalSeconds;
        if (_unackWarningCount < 3 && sinceLast >= WarningStepIntervalSec)
        {
            _unackWarningCount++;
            _lastWarningStepUtc = now;
            _ctrlLog.Warn("Watchdog", $"[{faultCode}] UYARI {_unackWarningCount}/3: {clipCtx} — operatör dönüşü yok!");
            if (_settings.AlarmSoundEnabled)
                TriggerAlarmBeepAsync(isRecovery: false, escalationLevel: _unackWarningCount == 2 ? 3 : 5, gain: _unackWarningCount == 2 ? 0.70 : 1.0);
        }

        if (_unackWarningCount >= 3)
        {
            double countdown = Math.Max(0.0, 5.0 - (now - _lastWarningStepUtc).TotalSeconds);
            if (countdown <= 0.0 && !_autoSkipCommandInFlight &&
                !string.Equals(_autoSkipSentForItemId, activeItemId, StringComparison.Ordinal))
            {
                _autoSkipCommandInFlight = true;
                _autoSkipSentForItemId = activeItemId;
                _ = ExecuteControllerWatchdogAutoSkipAsync(faultCode, clipCtx);
                return "— [UYARI 3/3] Dönüş gelmedi, sonraki klibe geçiliyor!";
            }
            return $"— [UYARI 3/3 • SON UYARI] {countdown:F0} sn içinde otomatik geçilecek!";
        }

        return $"— [UYARI {_unackWarningCount}/3] Dönüş gelmezse otomatik geçilecek";
    }

    private async Task ExecuteControllerWatchdogAutoSkipAsync(string faultCode, string clipCtx)
    {
        try
        {
            if (!_rpc.IsConnected) return;
            var resp = await _rpc.CallAsync("playlist.take_next", timeoutMs: 6000);
            if (resp.Ok)
            {
                _autoSkipBannerUntilUtc = DateTime.UtcNow.AddSeconds(20);
                _autoSkipBannerText = $"OTOMATİK GEÇİŞ: [{faultCode}] 3 uyarıya dönüş gelmedi — '{clipCtx}' atlandı!";
                _ctrlLog.Error("Watchdog", _autoSkipBannerText);
                await RefreshPlaylistAsync(forceRebuild: true);
            }
        }
        catch { }
        finally
        {
            _autoSkipCommandInFlight = false;
        }
    }

    private void AlarmFlashTimer_Tick(object? sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_currentAlarmCode))
        {
            _alarmFlashTimer?.Stop();
            return;
        }

        var esc = ComputeAlarmEscalation();
        _alarmEscalationLevel = esc.Level;

        // Dynamically accelerate visual flash rate as alarm escalates
        if (!_alarmAcknowledged && _alarmFlashTimer != null)
        {
            int targetMs = esc.FlashMs;
            if ((int)_alarmFlashTimer.Interval.TotalMilliseconds != targetMs)
                _alarmFlashTimer.Interval = TimeSpan.FromMilliseconds(targetMs);
        }

        _alarmFlashPhase = !_alarmFlashPhase;
        UpdateAlarmBadgeText();
        UpdateAlarmBannerVisual();

        // Escalating audible alert: volume increases, tone intensifies, interval shortens until ACK
        if (!_alarmAcknowledged && _settings.AlarmSoundEnabled &&
            (DateTime.UtcNow - _lastAlarmBeepUtc).TotalSeconds >= esc.RepeatSec)
        {
            _lastAlarmBeepUtc = DateTime.UtcNow;
            TriggerAlarmBeepAsync(
                isRecovery: _currentAlarmCode == "AUTO_SKIP_NOTICE",
                escalationLevel: esc.Level,
                gain: esc.Gain);
        }
    }

    private void UpdateAlarmBannerVisual()
    {
        bool warn = IsWarningSeverityAlarm(_currentAlarmCode);
        if (_alarmAcknowledged)
        {
            BroadcastAlarmBanner.Background = warn ? AlarmWarnAckBrush : AlarmCritAckBrush;
            return;
        }
        BroadcastAlarmBanner.Background = warn
            ? (_alarmFlashPhase ? AlarmWarnOnBrush : AlarmWarnOffBrush)
            : (_alarmFlashPhase ? AlarmCritOnBrush : AlarmCritOffBrush);
    }

    private void TriggerAlarmBeepAsync(bool isRecovery, int escalationLevel = 1, double gain = 0.25)
    {
        if (Interlocked.CompareExchange(ref _alarmBeepInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                PlayEscalationWaveSync(escalationLevel, gain, isRecovery);
            }
            finally
            {
                Interlocked.Exchange(ref _alarmBeepInFlight, 0);
            }
        });
    }

    private void PlayEscalationWaveSync(int level, double gain, bool isRecovery)
    {
        try
        {
            (double FreqHz, int DurMs, int GapMs)[] pattern;
            double harmonicRichness;

            if (isRecovery)
            {
                pattern = [(740.0, 100, 45), (1046.5, 160, 0)];
                harmonicRichness = 0.08;
            }
            else
            {
                switch (Math.Clamp(level, 1, 5))
                {
                    case 1:
                        pattern = [(820.0, 120, 65), (1046.5, 130, 0)];
                        harmonicRichness = 0.08;
                        break;
                    case 2:
                        pattern = [(880.0, 120, 55), (1174.7, 145, 0)];
                        harmonicRichness = 0.14;
                        break;
                    case 3:
                        pattern = [(932.3, 110, 45), (1244.5, 110, 45), (1480.0, 150, 0)];
                        harmonicRichness = 0.22;
                        break;
                    case 4:
                        pattern = [(987.8, 100, 38), (1396.9, 100, 38), (1760.0, 165, 0)];
                        harmonicRichness = 0.30;
                        break;
                    default:
                        pattern = [(1046.5, 95, 32), (1568.0, 95, 32), (1046.5, 95, 32), (1975.5, 180, 0)];
                        harmonicRichness = 0.38;
                        break;
                }
            }

            byte[] wav = BuildToneSequenceWav(pattern, Math.Clamp(gain, 0.10, 1.00), harmonicRichness);
            using var ms = new MemoryStream(wav);
            using var player = new SoundPlayer(ms);
            lock (_alarmPlayerLock)
            {
                _activeAlarmPlayer = player;
            }
            try
            {
                player.PlaySync();
            }
            finally
            {
                lock (_alarmPlayerLock)
                {
                    if (ReferenceEquals(_activeAlarmPlayer, player))
                        _activeAlarmPlayer = null;
                }
            }
        }
        catch
        {
            try { SystemSounds.Exclamation.Play(); } catch { }
        }
    }

    private static byte[] BuildToneSequenceWav((double FreqHz, int DurMs, int GapMs)[] notes, double gain, double harmonicRichness)
    {
        const int sampleRate = 44100;
        const short bitsPerSample = 16;
        const short channels = 1;

        int totalSamples = 0;
        foreach (var n in notes)
        {
            totalSamples += (int)(sampleRate * (n.DurMs / 1000.0));
            totalSamples += (int)(sampleRate * (n.GapMs / 1000.0));
        }

        int dataBytes = totalSamples * (bitsPerSample / 8) * channels;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // Standard RIFF/WAVE PCM header
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        // Normalize waveform peak before scaling by gain so 1.00 is loud & distortion-free
        double h1 = 1.0;
        double h2 = harmonicRichness * 0.65;
        double h3 = harmonicRichness * 0.35;
        double norm = 1.0 / (h1 + h2 + h3);
        double maxAmp = 31000.0 * gain * norm;
        int fadeSamples = (int)(sampleRate * 0.006); // 6 ms click-free attack/release

        foreach (var n in notes)
        {
            int toneSamples = (int)(sampleRate * (n.DurMs / 1000.0));
            double omega = 2.0 * Math.PI * n.FreqHz / sampleRate;
            for (int i = 0; i < toneSamples; i++)
            {
                double env = 1.0;
                if (i < fadeSamples)
                    env = 0.5 * (1.0 - Math.Cos(Math.PI * i / fadeSamples));
                else if (i >= toneSamples - fadeSamples)
                    env = 0.5 * (1.0 - Math.Cos(Math.PI * (toneSamples - 1 - i) / fadeSamples));

                double phase = omega * i;
                double sample = (h1 * Math.Sin(phase)) + (h2 * Math.Sin(2.0 * phase)) + (h3 * Math.Sin(3.0 * phase));
                short pcm = (short)Math.Clamp(Math.Round(sample * env * maxAmp), short.MinValue, short.MaxValue);
                bw.Write(pcm);
            }

            int gapSamples = (int)(sampleRate * (n.GapMs / 1000.0));
            for (int i = 0; i < gapSamples; i++)
                bw.Write((short)0);
        }

        return ms.ToArray();
    }
}
