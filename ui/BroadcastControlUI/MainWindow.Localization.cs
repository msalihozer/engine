using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private readonly List<PlaylistItemDto> _clipboardItems = new();
    private bool IsEnglish => string.Equals(_settings.Language, "EN", StringComparison.OrdinalIgnoreCase);
    private bool IsLightTheme => string.Equals(_settings.Theme, "LIGHT", StringComparison.OrdinalIgnoreCase);

    // =========================================================================
    // DARK / LIGHT THEME SWITCHER
    // =========================================================================

    private void ThemeSwitchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string theme) return;
        _settings.Theme = theme;
        _settings.Save();
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        bool light = IsLightTheme;
        PlaylistItemDto.IsLightTheme = light;
        DailySyncRow.IsLightTheme = light;

        var res = Application.Current.Resources;
        if (light)
        {
            // AÇIK ANTRASİT (Light Anthracite) + Semerkand TV Kurumsal Vurgular (Turkuaz, Altın, Lacivert)
            res["BgDeep"]             = new SolidColorBrush(Color.FromRgb(203, 210, 218)); // #CBD2DA
            res["BgTopBar"]           = new SolidColorBrush(Color.FromRgb(218, 224, 231)); // #DAE0E7
            res["BgToolbar"]          = new SolidColorBrush(Color.FromRgb(210, 216, 224)); // #D2D8E0
            res["BgCapsule"]          = new SolidColorBrush(Color.FromRgb(226, 230, 236)); // #E2E6EC
            res["BgGrid"]             = new SolidColorBrush(Color.FromRgb(230, 234, 239)); // #E6EAEF
            res["BgGridAlt"]          = new SolidColorBrush(Color.FromRgb(220, 225, 232)); // #DCE1E8
            res["BgHeader"]           = new SolidColorBrush(Color.FromRgb(196, 204, 214)); // #C4CCD6
            res["GridLineBrush"]      = new SolidColorBrush(Color.FromRgb(172, 182, 196)); // #ACB6C4
            res["BgPanel"]            = new SolidColorBrush(Color.FromRgb(227, 231, 237)); // #E3E7ED
            res["BgTile"]             = new SolidColorBrush(Color.FromRgb(228, 232, 238)); // #E4E8EE
            res["BgRail"]             = new SolidColorBrush(Color.FromRgb(198, 206, 216)); // #C6CED8
            res["BgDrawer"]           = new SolidColorBrush(Color.FromRgb(211, 217, 226)); // #D3D9E2
            res["BgCard"]             = new SolidColorBrush(Color.FromRgb(227, 231, 237)); // #E3E7ED
            res["BgCardHeader"]       = new SolidColorBrush(Color.FromRgb(202, 210, 220)); // #CAD2DC
            res["BgCardSub"]          = new SolidColorBrush(Color.FromRgb(216, 222, 230)); // #D8DEE6
            res["BorderSubtle"]       = new SolidColorBrush(Color.FromRgb(166, 177, 192)); // #A6B1C0
            res["TextPrimary"]        = new SolidColorBrush(Color.FromRgb(24, 32, 43));    // #18202B
            res["TextMuted"]          = new SolidColorBrush(Color.FromRgb(70, 83, 100));   // #465364
            res["TextHeaderAccent"]   = new SolidColorBrush(Color.FromRgb(22, 58, 104));   // Semerkand Lacivert
            res["TextAccentWarm"]     = new SolidColorBrush(Color.FromRgb(140, 98, 20));   // Semerkand Altın
            res["AccentLogoBrush"]    = new SolidColorBrush(Color.FromRgb(140, 98, 20));   // Semerkand Altın
            res["AccentTrimBrush"]    = new SolidColorBrush(Color.FromRgb(0, 100, 112));   // Semerkand Turkuaz
            res["TileElapsedFg"]      = new SolidColorBrush(Color.FromRgb(0, 109, 119));   // Semerkand Turkuaz
            res["TileElapsedSubFg"]   = new SolidColorBrush(Color.FromRgb(0, 86, 95));
            res["TileElapsedBorder"]  = new SolidColorBrush(Color.FromRgb(0, 122, 135));
            res["TileRemainingFg"]    = new SolidColorBrush(Color.FromRgb(22, 62, 112));   // Semerkand Lacivert
            res["TileRemainingSubFg"] = new SolidColorBrush(Color.FromRgb(29, 78, 137));
            res["TileRemainingBorder"]= new SolidColorBrush(Color.FromRgb(45, 95, 154));
            res["TileNeutralFg"]      = new SolidColorBrush(Color.FromRgb(24, 32, 43));
            res["TileMissingFg"]      = new SolidColorBrush(Color.FromRgb(168, 28, 36));
            res["TileMissingBorder"]  = new SolidColorBrush(Color.FromRgb(198, 114, 120));
            res["TileWarnFg"]         = new SolidColorBrush(Color.FromRgb(146, 98, 16));   // Semerkand Altın
            res["TileWarnBorder"]     = new SolidColorBrush(Color.FromRgb(184, 134, 45));
            res["BannerWarnBg"]       = new SolidColorBrush(Color.FromRgb(236, 224, 192));
            res["BannerWarnBorder"]   = new SolidColorBrush(Color.FromRgb(168, 124, 40));
            res["BannerWarnFg"]       = new SolidColorBrush(Color.FromRgb(112, 74, 12));
            res["StatusOkFg"]         = new SolidColorBrush(Color.FromRgb(0, 109, 119));   // Semerkand Turkuaz
            res["StatusErrFg"]        = new SolidColorBrush(Color.FromRgb(168, 28, 36));
            res["BtnBg"]              = new SolidColorBrush(Color.FromRgb(214, 220, 228)); // #D6DCE4
            res["BtnBorder"]          = new SolidColorBrush(Color.FromRgb(154, 166, 182)); // #9AA6B6
            res["BtnHoverBg"]         = new SolidColorBrush(Color.FromRgb(195, 204, 216)); // #C3CCD8
            res["InputBg"]            = new SolidColorBrush(Color.FromRgb(239, 242, 246)); // #EFF2F6
        }
        else
        {
            res["BgDeep"]             = new SolidColorBrush(Color.FromRgb(15, 18, 24));
            res["BgTopBar"]           = new SolidColorBrush(Color.FromRgb(19, 23, 34));
            res["BgToolbar"]          = new SolidColorBrush(Color.FromRgb(20, 25, 35));
            res["BgCapsule"]          = new SolidColorBrush(Color.FromRgb(27, 34, 48));
            res["BgGrid"]             = new SolidColorBrush(Color.FromRgb(18, 22, 32));
            res["BgGridAlt"]          = new SolidColorBrush(Color.FromRgb(23, 28, 40));
            res["BgHeader"]           = new SolidColorBrush(Color.FromRgb(30, 38, 54));
            res["GridLineBrush"]      = new SolidColorBrush(Color.FromRgb(43, 55, 77));
            res["BgPanel"]            = new SolidColorBrush(Color.FromRgb(23, 28, 38));
            res["BgTile"]             = new SolidColorBrush(Color.FromRgb(7, 9, 13));
            res["BgRail"]             = new SolidColorBrush(Color.FromRgb(19, 23, 32));
            res["BgDrawer"]           = new SolidColorBrush(Color.FromRgb(19, 22, 30));
            res["BgCard"]             = new SolidColorBrush(Color.FromRgb(27, 31, 39));
            res["BgCardHeader"]       = new SolidColorBrush(Color.FromRgb(34, 41, 56));
            res["BgCardSub"]          = new SolidColorBrush(Color.FromRgb(18, 22, 31));
            res["BorderSubtle"]       = new SolidColorBrush(Color.FromRgb(40, 49, 66));
            res["TextPrimary"]        = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            res["TextMuted"]          = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            res["TextHeaderAccent"]   = new SolidColorBrush(Color.FromRgb(147, 197, 253));
            res["TextAccentWarm"]     = new SolidColorBrush(Color.FromRgb(252, 211, 77));
            res["AccentLogoBrush"]    = new SolidColorBrush(Color.FromRgb(252, 211, 77));
            res["AccentTrimBrush"]    = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            res["TileElapsedFg"]      = new SolidColorBrush(Color.FromRgb(0, 230, 118));
            res["TileElapsedSubFg"]   = new SolidColorBrush(Color.FromRgb(74, 222, 128));
            res["TileElapsedBorder"]  = new SolidColorBrush(Color.FromRgb(31, 58, 42));
            res["TileRemainingFg"]    = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            res["TileRemainingSubFg"] = new SolidColorBrush(Color.FromRgb(125, 211, 252));
            res["TileRemainingBorder"]= new SolidColorBrush(Color.FromRgb(30, 58, 95));
            res["TileNeutralFg"]      = new SolidColorBrush(Color.FromRgb(226, 232, 240));
            res["TileMissingFg"]      = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            res["TileMissingBorder"]  = new SolidColorBrush(Color.FromRgb(76, 29, 36));
            res["TileWarnFg"]         = new SolidColorBrush(Color.FromRgb(234, 179, 8));
            res["TileWarnBorder"]     = new SolidColorBrush(Color.FromRgb(74, 63, 19));
            res["BannerWarnBg"]       = new SolidColorBrush(Color.FromRgb(58, 45, 12));
            res["BannerWarnBorder"]   = new SolidColorBrush(Color.FromRgb(255, 179, 0));
            res["BannerWarnFg"]       = new SolidColorBrush(Color.FromRgb(255, 224, 130));
            res["StatusOkFg"]         = new SolidColorBrush(Color.FromRgb(134, 239, 172));
            res["StatusErrFg"]        = new SolidColorBrush(Color.FromRgb(252, 165, 165));
            res["BtnBg"]              = new SolidColorBrush(Color.FromRgb(34, 41, 56));
            res["BtnBorder"]          = new SolidColorBrush(Color.FromRgb(54, 65, 86));
            res["BtnHoverBg"]         = new SolidColorBrush(Color.FromRgb(48, 59, 80));
            res["InputBg"]            = new SolidColorBrush(Color.FromRgb(11, 14, 20));
        }

        ThemeDarkBtn.Background = light ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(21, 101, 192));
        ThemeDarkBtn.Foreground = light ? (Brush)res["TextPrimary"] : Brushes.White;
        ThemeLightBtn.Background = light ? new SolidColorBrush(Color.FromRgb(21, 101, 192)) : Brushes.Transparent;
        ThemeLightBtn.Foreground = light ? Brushes.White : (Brush)res["TextPrimary"];

        bool en = IsEnglish;
        LangTrBtn.Foreground = en ? (Brush)res["TextPrimary"] : Brushes.White;
        LangEnBtn.Foreground = en ? Brushes.White : (Brush)res["TextPrimary"];

        // Refresh all floating windows if any are popped out
        foreach (var win in _floatingWindows.Values)
        {
            win.Background = (Brush)res["BgCard"];
            win.Foreground = (Brush)res["TextPrimary"];
        }

        RefreshRailHighlights();
        UpdateConnectionIndicator(_wasConnected);
        ReapplyThemeToLiveStatusWidgets();

        PlaylistGrid.Items.Refresh();
        DailySyncGrid.Items.Refresh();
        MamSearchGrid.Items.Refresh();
        ArchiveSearchGrid.Items.Refresh();
        LocalClipsGrid.Items.Refresh();
        MamBannerSearchGrid.Items.Refresh();
        LogsGrid.Items.Refresh();
    }

    private Brush ThemeOkBrush => IsLightTheme
        ? new SolidColorBrush(Color.FromRgb(21, 128, 61))
        : Brushes.LightGreen;

    private Brush ThemeWarnBrush => IsLightTheme
        ? new SolidColorBrush(Color.FromRgb(180, 83, 9))
        : Brushes.Khaki;

    private Brush ThemeErrBrush => IsLightTheme
        ? new SolidColorBrush(Color.FromRgb(185, 28, 28))
        : Brushes.LightCoral;

    private Brush ThemeInfoBrush => IsLightTheme
        ? new SolidColorBrush(Color.FromRgb(3, 105, 161))
        : Brushes.LightSkyBlue;

    private void ReapplyThemeToLiveStatusWidgets()
    {
        // Re-apply readable Light/Dark tints to top status badges & toggle buttons
        if (TopMamBadge.Text.Contains("BAĞLI", StringComparison.OrdinalIgnoreCase))
            TopMamBadge.Foreground = ThemeInfoBrush;
        else if (TopMamBadge.Text.Contains("ÇEVRİMDIŞI", StringComparison.OrdinalIgnoreCase))
            TopMamBadge.Foreground = ThemeWarnBrush;

        if (TopOrchBadge.Text.Contains("BAĞLI", StringComparison.OrdinalIgnoreCase))
            TopOrchBadge.Foreground = ThemeOkBrush;
        else if (TopOrchBadge.Text.Contains("ÇEVRİMDIŞI", StringComparison.OrdinalIgnoreCase) || TopOrchBadge.Text.Contains("HATA", StringComparison.OrdinalIgnoreCase))
            TopOrchBadge.Foreground = ThemeErrBrush;

        if (TopTransfer202Badge.Text.Contains("AKTİF", StringComparison.OrdinalIgnoreCase))
            TopTransfer202Badge.Foreground = ThemeOkBrush;
        else if (TopTransfer202Badge.Text.Contains("KISMI", StringComparison.OrdinalIgnoreCase) || TopTransfer202Badge.Text.Contains("BEKLENİYOR", StringComparison.OrdinalIgnoreCase))
            TopTransfer202Badge.Foreground = ThemeWarnBrush;
        else if (TopTransfer202Badge.Text.Contains("ÇEVRİMDIŞI", StringComparison.OrdinalIgnoreCase))
            TopTransfer202Badge.Foreground = ThemeErrBrush;

        if (TopGenlockText.Text.Contains("REF:", StringComparison.OrdinalIgnoreCase) || TopGenlockText.Text.Contains("Reference", StringComparison.OrdinalIgnoreCase))
            TopGenlockText.Foreground = _lastGenlockOk ? ThemeOkBrush : ThemeErrBrush;

        if (HeadphoneBtn != null && !_headphoneActive)
        {
            HeadphoneBtn.Background = (Brush)Application.Current.Resources["BtnBg"];
            HeadphoneBtn.Foreground = (Brush)Application.Current.Resources["TextPrimary"];
        }

        if (TopMamBadge.Text.Contains("BAĞLANTI YOK", StringComparison.OrdinalIgnoreCase))
            TopMamBadge.Foreground = ThemeWarnBrush;

        if (TopTransfer202Badge.Text.Contains("UYARILI", StringComparison.OrdinalIgnoreCase) || TopTransfer202Badge.Text.Contains("KAYIT YOK", StringComparison.OrdinalIgnoreCase))
            TopTransfer202Badge.Foreground = ThemeWarnBrush;

        ReapplyHealthBadgeThemes();
        UpdateSearchSourceButtonColors();
        UpdateBannerTabColors();
        UpdateLogoPresetHighlights(_lastLogoFileForTheme);
    }

    // =========================================================================
    // BILINGUAL UI SWITCHER (TR / EN)
    // =========================================================================

    private void LanguageSwitchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string lang) return;
        _settings.Language = lang;
        _settings.Save();
        ApplyLanguage();
    }

    private void ApplyLanguage()
    {
        bool en = IsEnglish;

        LangTrBtn.Background = en ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(21, 101, 192));
        LangEnBtn.Background = en ? new SolidColorBrush(Color.FromRgb(21, 101, 192)) : Brushes.Transparent;

        Title = en
            ? $"{_settings.ChannelName} — Broadcast Playout MCR Controller"
            : $"{_settings.ChannelName} — Yayın Playout Kontrol Merkezi";

        // 8 LCD Timing Tiles
        LblTileElapsed.Text = en ? "Elapsed" : "Geçen Süre";
        LblTileRemaining.Text = en ? "Remaining" : "Kalan Süre";
        LblTileRundownTotal.Text = en ? "Rundown Total" : "Akış Toplamı";
        LblTileRundownEnd.Text = en ? "Rundown End" : "Akış Bitişi";
        LblTileBreakRem.Text = en ? "Break Remaining" : "Reklama Kalan";
        LblTileNextMissing.Text = en ? "Next Missing" : "Sonraki Eksik";
        LblTileNextWarning.Text = en ? "Next Warning" : "Sonraki Uyarı";
        LblTileCurrentTime.Text = en ? "Current Time" : "Güncel Saat";

        LblBroadcastMonitorTitle.Text = en ? "📺 Broadcast Monitor" : "📺 Yayın Ekranı";
        ToggleProgramMonitorBtn.Content = _programMonitorOpen
            ? (en ? "⏹ Hide Monitor" : "⏹ Ekranı Kapat")
            : (en ? "▶ Show Broadcast Monitor" : "▶ Yayın Ekranını Aç");
        if (!_programMonitorOpen)
        {
            MonitorStatusNote.Text = en
                ? "Closed (click to open zero-impact live broadcast preview)"
                : "Kapalı (Tıklayınca yayını etkilemeyen canlı ön izleme açılır)";
        }

        // Toolbar Buttons & Tooltips
        BtnTransportCue.ToolTip = en ? "CUE — Queue selected item as next to air" : "CUE — Seçili satırı sıradaki (kafaya al) olarak hazırla";
        BtnTransportPlay.ToolTip = en ? "PLAY — Start / resume playback" : "OYNAT — Yayını başlat / devam ettir";
        BtnTransportPause.ToolTip = en ? "HOLD / PAUSE — Freeze current frame" : "DURAKLAT — Görüntüyü dondur";
        BtnTransportNext.ToolTip = en ? "TAKE NEXT — Switch immediately to cued/next item" : "SONRAKİ — Hazırlanan (CUE) / sıradaki klibe anında geç";
        BtnTransportJump.ToolTip = en ? "JUMP — Immediately air selected item" : "ATLA (JUMP) — Seçili satırı hemen yayına al";
        BtnTransportStop.ToolTip = en ? "STOP — Stop playback" : "DURDUR — Yayını durdur";

        BtnCut.Content = en ? "✂ Cut" : "✂ Kes";
        BtnCopy.Content = en ? "📋 Copy" : "📋 Kopyala";
        BtnPaste.Content = en ? "📌 Paste" : "📌 Yapıştır";
        BtnInsertLive.Content = en ? "📡 Add Live" : "📡 Canlı Ekle";
        BtnGoToOnAir.Content = en ? "🎯 Go to On-Air" : "🎯 Yayına Git";

        LiveOverrideBtn.Content = en ? "LIVE" : "CANLI";
        LiveOverrideBtn.ToolTip = en
            ? "LIVE OVERRIDE — Temporarily bypass playlist and route SDI Input directly to SDI 1 On-Air (confirmation required)"
            : "CANLI YAYIN (OVERRIDE) — Akışı geçici olarak ezip SDI girişini anında yayına verir (onay ister)";
        EmergencySlateBtn.Content = en ? "SLATE" : "ACİL";
        EmergencySlateBtn.ToolTip = en
            ? "EMERGENCY SLATE — Immediately cut program to failsafe technical slate (confirmation required)"
            : "ACİL DURUM (SLATE) — Yayını anında kesip güvenli acil durum ekranına (failsafe) geçer (onay ister)";
        BtnLoadPlaylist.Content = en ? "📂 Load List" : "📂 Liste Yükle";
        BtnVerifyFiles.Content = en ? "✓ Check" : "✓ Kontrol Et";
        BtnColumns.Content = en ? "⚙ Columns" : "⚙ Sütunlar";
        BtnClearPlaylist.Content = en ? "🗑 Clear" : "🗑 Temizle";

        // Rundown DataGrid Column Headers (NO ABBREVIATIONS!)
        ColNo.Header = en ? "Number" : "Sıra";
        ColStatus.Header = en ? "Symbol" : "Simge";
        ColStartTime.Header = en ? "Start Time" : "Başlangıç Saati";
        ColP1.Header = en ? "Player 1" : "Oynatıcı 1";
        ColSee.Header = en ? "File Status" : "Dosya Durumu";
        ColName.Header = en ? "Program / Clip Name" : "Program / Klip Adı";
        ColFileId.Header = en ? "File Identifier" : "Dosya Kimliği";
        ColTrimIn.Header = en ? "Trim In" : "Trim Giriş";
        ColTrimOut.Header = en ? "Trim Out" : "Trim Çıkış";
        ColDuration.Header = en ? "Duration" : "Süre";
        ColLogo.Header = "Logo";
        ApplySavedColumnVisibility();

        // Context Menu
        CtxGoToOnAir.Header = en ? "🎯 Go to On-Air Item (Ctrl+G)" : "🎯 Yayındaki Öğeye Git (Ctrl+G)";
        CtxCue.Header = en ? "▼ CUE as Next Item" : "▼ Sıradaki Olarak CUE Et (Kafaya Al)";
        CtxJump.Header = en ? "↪ JUMP to This Item (On-Air Now)" : "↪ Bu Satıra JUMP (Hemen Yayına Al)";
        CtxInsertLive.Header = en ? "📡 Insert LIVE Below Selection" : "📡 Altına Canlı Yayın (LIVE) Ekle";
        CtxTransferClip.Header = en ? "🚀 Transfer Clip to 206 Server" : "🚀 Transfer İşlemi Yap (206'ya Aktar)";
        CtxPreviewClip.Header = en ? "🎬 Preview & Trim in Clip Player" : "🎬 Oynatıcıda Ön İzle & Trim Yap";
        CtxCut.Header = en ? "✂ Cut (Ctrl+X)" : "✂ Kes (Ctrl+X)";
        CtxCopy.Header = en ? "📋 Copy (Ctrl+C)" : "📋 Kopyala (Ctrl+C)";
        CtxPaste.Header = en ? "📌 Paste Below (Ctrl+V)" : "📌 Altına Yapıştır (Ctrl+V)";
        CtxLogoNormal.Header = en ? "🖼 Assign Logo: NORMAL" : "🖼 Logo Ata: NORMAL";
        CtxLogoCanli.Header = en ? "🖼 Assign Logo: LIVE" : "🖼 Logo Ata: CANLI";
        CtxLogoReklam.Header = en ? "🖼 Assign Logo: COMMERCIAL" : "🖼 Logo Ata: REKLAM";
        CtxLogoTekrar.Header = en ? "🖼 Assign Logo: REPEAT" : "🖼 Logo Ata: TEKRAR";
        CtxLogoOff.Header = en ? "🚫 Turn Logo OFF" : "🚫 Logo Kapat (OFF)";
        CtxLogoClear.Header = en ? "↺ Clear Logo Rule" : "↺ Logo Kuralını Temizle";
        CtxProps.Header = en ? "📋 Open Properties" : "📋 Özellikleri Aç";
        CtxMoveUp.Header = en ? "▲ Move Up" : "▲ Yukarı Taşı";
        CtxMoveDown.Header = en ? "▼ Move Down" : "▼ Aşağı Taşı";
        CtxDelete.Header = en ? "🗑 Delete Selected (Del)" : "🗑 Seçili Satırı Sil (Del)";

        // Far-Right Rail Labels
        LblRailDailySync.Text = en ? "Daily" : "Liste";
        LblRailLogo.Text = "Logo";
        LblRailBanner.Text = en ? "Banner" : "Bant";
        LblRailSubtitle.Text = en ? "Subtitle" : "Altyazı";
        LblRailSearch.Text = en ? "Search" : "Arama";
        LblRailClock.Text = en ? "Clock" : "Saat";
        LblRailImsakiye.Text = en ? "HTML" : "İmsakiye";
        LblRailClipPlayer.Text = en ? "Player" : "Oynatıcı";
        LblRailProps.Text = en ? "Props" : "Özellik";
        LblRailSettings.Text = en ? "Settings" : "Ayarlar";

        // Bottom Row Color Legend
        LegOnAir.Text = en ? "On-Air" : "Yayında";
        LegCued.Text = en ? "Cued" : "Sıradaki";
        LegLive.Text = en ? "Live" : "Canlı (LIVE)";
        LegError.Text = en ? "Error" : "Hata";
        LegMissing.Text = en ? "Missing" : "Bulunmayan";
        ApplyTheme();

        // Update screen-fit responsive right dock width on smaller displays
        if (ActualWidth > 0 && ActualWidth < 1250 && _lastDockWidth > 380)
        {
            _lastDockWidth = 370;
        }
    }

    // =========================================================================
    // PLAYLIST COLUMN CHOOSER (RIGHT-CLICK ANY HEADER OR CLICK "⚙ Sütunlar")
    // =========================================================================

    private (string Key, DataGridColumn Col)[] GetConfigurableColumns() =>
    [
        ("NO",        ColNo),
        ("STATUS",    ColStatus),
        ("STARTTIME", ColStartTime),
        ("P1",        ColP1),
        ("SEE",       ColSee),
        ("NAME",      ColName),
        ("FILEID",    ColFileId),
        ("TRIMIN",    ColTrimIn),
        ("TRIMOUT",   ColTrimOut),
        ("DURATION",  ColDuration),
        ("LOGO",      ColLogo)
    ];

    private void ApplySavedColumnVisibility()
    {
        var hidden = new HashSet<string>(_settings.HiddenPlaylistColumns ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, col) in GetConfigurableColumns())
        {
            // Keep Program / Clip Name always visible so operator cannot lock out the table
            if (key == "NAME")
            {
                col.Visibility = Visibility.Visible;
                continue;
            }
            col.Visibility = hidden.Contains(key) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private ContextMenu BuildColumnChooserMenu()
    {
        var res = Application.Current.Resources;
        var menu = new ContextMenu
        {
            Background = (Brush)res["BgCard"],
            Foreground = (Brush)res["TextPrimary"],
            BorderBrush = (Brush)res["BorderSubtle"]
        };

        foreach (var (key, col) in GetConfigurableColumns())
        {
            var mi = new MenuItem
            {
                Header = col.Header?.ToString() ?? key,
                IsCheckable = true,
                IsChecked = col.Visibility == Visibility.Visible,
                IsEnabled = key != "NAME",
                Tag = key
            };
            mi.Click += (_, _) =>
            {
                col.Visibility = mi.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                _settings.HiddenPlaylistColumns = GetConfigurableColumns()
                    .Where(x => x.Col.Visibility != Visibility.Visible)
                    .Select(x => x.Key)
                    .ToList();
                _settings.Save();
            };
            menu.Items.Add(mi);
        }

        menu.Items.Add(new Separator());
        var showAll = new MenuItem { Header = IsEnglish ? "✓ Show All Columns" : "✓ Tüm Sütunları Göster" };
        showAll.Click += (_, _) =>
        {
            _settings.HiddenPlaylistColumns.Clear();
            _settings.Save();
            ApplySavedColumnVisibility();
        };
        menu.Items.Add(showAll);
        return menu;
    }

    private void ColumnHeader_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var menu = BuildColumnChooserMenu();
        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ColumnChooserBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = BuildColumnChooserMenu();
        menu.PlacementTarget = sender as UIElement;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // =========================================================================
    // GO TO ON-AIR (CTRL+G / CONTEXT MENU / TOOLBAR)
    // =========================================================================

    private void GoToOnAirBtn_Click(object sender, RoutedEventArgs e)
    {
        var target = _playlist.FirstOrDefault(i => i.State == "ON_AIR")
                     ?? _playlist.FirstOrDefault(i => i.State == "CUED");

        if (target == null)
        {
            BottomStatusLeft.Text = IsEnglish
                ? "No item is currently ON-AIR or CUED."
                : "Şu an yayında (ON-AIR) veya sırada (CUED) öğe yok.";
            return;
        }

        PlaylistGrid.SelectedItems.Clear();
        PlaylistGrid.SelectedItem = target;
        PlaylistGrid.UpdateLayout();
        PlaylistGrid.ScrollIntoView(target);
        PlaylistGrid.Focus();
    }

    // =========================================================================
    // INSERT LIVE BELOW SELECTED ROW
    // =========================================================================

    private async void InsertLiveBelowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show(
                IsEnglish ? "Connect to Playout Engine first." : "Önce Yayın Motoruna bağlanın.",
                IsEnglish ? "Not Connected" : "Bağlantı Yok",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new InsertLiveDialog(IsEnglish) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        int targetIdx = PlaylistGrid.SelectedIndex >= 0 ? PlaylistGrid.SelectedIndex + 1 : _playlist.Count;
        long durFrames = (long)dlg.DurationMinutes * 60L * 25L;

        var resp = await _rpc.CallAsync("playlist.add_live", new
        {
            title = dlg.LiveTitle,
            duration_frames = durFrames,
            insert_index = targetIdx,
            logo_file = dlg.LogoFile
        });

        if (resp.Ok && resp.Result.TryGetProperty("item_id", out var idEl))
        {
            string newId = idEl.GetString() ?? "";
            // Fallback for v1.5.0 engine before v1.5.1 upgrade: move newly appended LIVE to targetIdx + set logo
            if (!string.IsNullOrEmpty(newId))
            {
                await RefreshPlaylistAsync();
                int curIdx = _playlist.ToList().FindIndex(x => x.Id == newId);
                if (curIdx >= 0 && curIdx != targetIdx && targetIdx < _playlist.Count)
                {
                    await _rpc.CallAsync("playlist.move", new { item_id = newId, to_index = targetIdx });
                }
                if (!string.IsNullOrWhiteSpace(dlg.LogoFile))
                {
                    await _rpc.CallAsync("playlist.update_item", new { item_id = newId, logo_file = dlg.LogoFile });
                }

                // Ensure the item immediately AFTER the inserted LIVE row returns to Normal/Commercial logo if its logo is empty
                if (!string.IsNullOrWhiteSpace(dlg.LogoFile) &&
                    !string.Equals(dlg.LogoFile, "Semerkand_Tv_Logo_Corner_HD.mov", StringComparison.OrdinalIgnoreCase))
                {
                    await RefreshPlaylistAsync();
                    int finalLiveIdx = _playlist.ToList().FindIndex(x => x.Id == newId);
                    if (finalLiveIdx >= 0 && finalLiveIdx + 1 < _playlist.Count)
                    {
                        var nextItem = _playlist[finalLiveIdx + 1];
                        if (nextItem.Type != "LIVE" && string.IsNullOrWhiteSpace(nextItem.LogoFile))
                        {
                            string returnLogo = nextItem.IsCommercialItem
                                ? "Semerkand_Tv_Logo_Corner_HD_Reklam.png"
                                : "Semerkand_Tv_Logo_Corner_HD.mov";
                            await _rpc.CallAsync("playlist.update_item", new { item_id = nextItem.Id, logo_file = returnLogo });
                        }
                    }
                }
            }
            await RefreshPlaylistAsync();
            _ctrlLog.Info("Operator", $"Canlı yayın (LIVE) eklendi: {dlg.LiveTitle} (sıra #{targetIdx + 1}, logo: {dlg.LogoFile})");
        }
    }

    // =========================================================================
    // CUT / COPY / PASTE (MULTI-ROW SHIFT SELECTION SUPPORTED!)
    // =========================================================================

    private List<PlaylistItemDto> GetOrderedSelectedPlaylistItems()
    {
        var selectedSet = new HashSet<string>(
            PlaylistGrid.SelectedItems.OfType<PlaylistItemDto>().Select(x => x.Id));
        return _playlist.Where(x => selectedSet.Contains(x.Id)).ToList();
    }

    private void CopySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        var items = GetOrderedSelectedPlaylistItems();
        if (items.Count == 0) return;
        _clipboardItems.Clear();
        _clipboardItems.AddRange(items);
        BottomStatusLeft.Text = IsEnglish
            ? $"Copied {items.Count} item(s). Press Ctrl+V to paste below selection."
            : $"{items.Count} satır kopyalandı. Seçili satırın altına yapıştırmak için Ctrl+V basın.";
    }

    private async void CutSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected) return;
        var items = GetOrderedSelectedPlaylistItems();
        if (items.Count == 0) return;

        var movable = items.Where(i => i.State != "ON_AIR").ToList();
        if (movable.Count == 0)
        {
            MessageBox.Show(
                IsEnglish ? "Cannot cut the currently ON-AIR item." : "Şu an yayında (ON-AIR) olan satır kesilemez.",
                IsEnglish ? "Protected" : "Korumalı",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _clipboardItems.Clear();
        _clipboardItems.AddRange(movable);

        foreach (var it in movable)
        {
            await _rpc.CallAsync("playlist.remove", new { item_id = it.Id });
        }
        await RefreshPlaylistAsync();
        BottomStatusLeft.Text = IsEnglish
            ? $"Cut {movable.Count} item(s). Press Ctrl+V to paste below selection."
            : $"{movable.Count} satır kesildi. Yapıştırmak için hedef satırı seçip Ctrl+V basın.";
    }

    private async void PasteBelowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rpc.IsConnected || _clipboardItems.Count == 0) return;

        int insertIdx = PlaylistGrid.SelectedIndex >= 0 ? PlaylistGrid.SelectedIndex + 1 : _playlist.Count;
        int pasted = 0;

        foreach (var src in _clipboardItems)
        {
            if (src.Type == "LIVE")
            {
                var r = await _rpc.CallAsync("playlist.add_live", new
                {
                    title = src.Title,
                    duration_frames = src.DurationFrames,
                    insert_index = insertIdx,
                    logo_file = src.LogoFile
                });
                if (r.Ok)
                {
                    if (r.Result.TryGetProperty("item_id", out var idEl))
                    {
                        string newId = idEl.GetString() ?? "";
                        await RefreshPlaylistAsync();
                        int curIdx = _playlist.ToList().FindIndex(x => x.Id == newId);
                        if (curIdx >= 0 && curIdx != insertIdx && insertIdx < _playlist.Count)
                            await _rpc.CallAsync("playlist.move", new { item_id = newId, to_index = insertIdx });
                        if (!string.IsNullOrWhiteSpace(src.LogoFile))
                            await _rpc.CallAsync("playlist.update_item", new { item_id = newId, logo_file = src.LogoFile });
                    }
                    pasted++;
                    insertIdx++;
                }
            }
            else
            {
                var r = await _rpc.CallAsync("playlist.add_clip", new
                {
                    path = src.FilePath,
                    title = src.Title,
                    in_frame = src.InFrame,
                    out_frame = src.OutFrame,
                    loop = src.Loop,
                    logo_file = src.LogoFile,
                    category = src.Category,
                    allow_missing = true,
                    expected_duration_frames = src.DurationFrames,
                    insert_index = insertIdx
                });
                if (r.Ok)
                {
                    pasted++;
                    insertIdx++;
                }
            }
        }

        await _rpc.CallAsync("playlist.verify_files");
        await RefreshPlaylistAsync();
        BottomStatusLeft.Text = IsEnglish
            ? $"Pasted {pasted} item(s)."
            : $"{pasted} satır yapıştırıldı.";
    }
}
