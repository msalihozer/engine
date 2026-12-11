using System.Media;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BroadcastControlUI.Models;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private DispatcherTimer? _alarmFlashTimer;
    private bool _alarmFlashPhase;
    private string _currentAlarmCode = "";
    private bool _alarmAcknowledged;
    private DateTime _lastAlarmBeepUtc = DateTime.MinValue;
    private int _alarmBeepInFlight;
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
        _alarmFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _alarmFlashTimer.Tick += AlarmFlashTimer_Tick;
        RefreshAlarmSoundButtons();
    }

    private void ShutdownBroadcastAlarmSystem()
    {
        _alarmFlashTimer?.Stop();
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
        _ctrlLog.Info("Alarm", _settings.AlarmSoundEnabled ? "MCR sesli alarm uyarısı AÇILDI." : "MCR sesli alarm uyarısı KAPATILDI.");
        if (_settings.AlarmSoundEnabled)
        {
            TriggerAlarmBeepAsync(isRecovery: true);
        }
    }

    private void AckBroadcastAlarmBtn_Click(object sender, RoutedEventArgs e)
    {
        _alarmAcknowledged = true;
        if (_currentAlarmCode == "AUTO_SKIP_NOTICE")
        {
            _autoSkipBannerUntilUtc = DateTime.MinValue;
            ClearBroadcastAlarmBanner();
            return;
        }
        BtnAckBroadcastAlarm.Content = "✓ Onaylandı (Sessiz)";
        BroadcastAlarmBanner.Background = IsWarningSeverityAlarm(_currentAlarmCode) ? AlarmWarnAckBrush : AlarmCritAckBrush;
        _ctrlLog.Info("Alarm", $"Operatör alarmı onayladı/susturdu: {_currentAlarmCode}");
    }

    private static bool IsWarningSeverityAlarm(string code) =>
        code is "AUDIO_SILENCE" or "AUTO_SKIP_NOTICE";

    private void UpdateBroadcastAlarmOffline()
    {
        if (!_hasEverConnected) return;
        ApplyActiveBroadcastAlarm(
            "ENGINE_OFFLINE",
            "YAYIN MOTORU (206) BAĞLANTISI KOPTU!",
            $"Hedef: {_settings.EngineHost}:{_settings.EnginePort} — Motor bağlantısı yeniden kuruluyor...");
    }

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

        // Priority-ordered critical broadcast alarms
        if (st.DecodeStallAlarmActive)
        {
            ApplyActiveBroadcastAlarm(
                "DECODE_STALL",
                $"DEKODER KİLİTLENDİ ({st.DecodeStallSec:F1} sn) — 3 sn'de otomatik atlanacak!",
                $"Klip: {clipCtx} | Buffer: {st.PlayoutBufferDepth}/{st.PlayoutBufferCapacity} | Underrun: {st.UnderrunFrames}");
        }
        else if (st.BlackAlarmActive)
        {
            string blackHint = st.AudioSilenceSec >= 3.0
                ? "15 sn'de otomatik atlanacak!"
                : "Ses aktif — 25 sn devam ederse otomatik atlanacak!";
            ApplyActiveBroadcastAlarm(
                "BLACK_SCREEN",
                $"YAYINDA SİYAH EKRAN ALGILANDI ({st.BlackScreenSec:F1} sn) — {blackHint}",
                $"Klip: {clipCtx} | PGM TC: {st.ProgramTc}");
        }
        else if (st.FreezeAlarmActive)
        {
            bool silentToo = st.SilenceAlarmActive || st.AudioSilenceSec >= 3.0;
            ApplyActiveBroadcastAlarm(
                "FREEZE_FRAME",
                silentToo
                    ? $"YAYIN GÖRÜNTÜSÜ DONDU + SESSİZ ({st.FreezeFrameSec:F1} sn) — 15 sn'de otomatik atlanacak!"
                    : $"SABİT GÖRÜNTÜ UYARISI ({st.FreezeFrameSec:F0} sn, ses aktif — otomatik atlama yapılmaz)",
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
            _currentAlarmCode = code;
            _alarmAcknowledged = false;
            _alarmFlashPhase = true;
            _lastAlarmBeepUtc = DateTime.MinValue;
            BtnAckBroadcastAlarm.Content = "🔇 Sesi Sustur / Onayla (ACK)";
            _ctrlLog.Error("Alarm", $"[{code}] {title} ({detail})");
            RefreshVisibleLogs();
        }

        BroadcastAlarmBadgeText.Text = code switch
        {
            "AUTO_SKIP_NOTICE" => "⚡ OTO KURTARMA",
            "AUDIO_SILENCE" => "🔇 SES ALARMI",
            "FAILSAFE_LOOP" => "🚨 ACİL INTRO",
            _ => "🚨 YAYIN ALARMI"
        };
        BroadcastAlarmTitleText.Text = title;
        BroadcastAlarmDetailText.Text = detail;

        if (BroadcastAlarmBanner.Visibility != Visibility.Visible)
        {
            BroadcastAlarmBanner.Visibility = Visibility.Visible;
        }

        if (_alarmFlashTimer != null && !_alarmFlashTimer.IsEnabled)
        {
            _alarmFlashTimer.Start();
        }

        if (isNewStage)
        {
            UpdateAlarmBannerVisual();
            if (_settings.AlarmSoundEnabled)
            {
                _lastAlarmBeepUtc = DateTime.UtcNow;
                TriggerAlarmBeepAsync(isRecovery: code == "AUTO_SKIP_NOTICE");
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
        _alarmFlashTimer?.Stop();
        BroadcastAlarmBanner.Visibility = Visibility.Collapsed;
    }

    private void AlarmFlashTimer_Tick(object? sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_currentAlarmCode))
        {
            _alarmFlashTimer?.Stop();
            return;
        }

        _alarmFlashPhase = !_alarmFlashPhase;
        UpdateAlarmBannerVisual();

        // Periodic audible alert every 3 seconds while unacknowledged
        if (!_alarmAcknowledged && _settings.AlarmSoundEnabled &&
            (DateTime.UtcNow - _lastAlarmBeepUtc).TotalSeconds >= 3.0)
        {
            _lastAlarmBeepUtc = DateTime.UtcNow;
            TriggerAlarmBeepAsync(isRecovery: _currentAlarmCode == "AUTO_SKIP_NOTICE");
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

    private void TriggerAlarmBeepAsync(bool isRecovery)
    {
        if (Interlocked.CompareExchange(ref _alarmBeepInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                if (isRecovery)
                {
                    Console.Beep(740, 110);
                    Thread.Sleep(50);
                    Console.Beep(1046, 160);
                }
                else
                {
                    Console.Beep(920, 130);
                    Thread.Sleep(60);
                    Console.Beep(1240, 150);
                }
            }
            catch
            {
                try { SystemSounds.Exclamation.Play(); } catch { }
            }
            finally
            {
                Interlocked.Exchange(ref _alarmBeepInFlight, 0);
            }
        });
    }
}
