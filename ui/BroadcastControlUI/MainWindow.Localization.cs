using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BroadcastControlUI.Models;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private readonly List<PlaylistItemDto> _clipboardItems = new();
    private readonly Dictionary<string, (string NextItemId, string PreviousLogoFile)> _autoReturnLogoSnapshots = new();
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
            // AÇIK STUDIO ANTRASİT + CANLI RENKLİ KARTLAR (Daylight MCR Studio)
            res["BgDeep"]             = new SolidColorBrush(Color.FromRgb(210, 218, 229)); // #D2DAE5
            res["BgTopBar"]           = new SolidColorBrush(Color.FromRgb(227, 233, 241)); // #E3E9F1
            res["BgToolbar"]          = new SolidColorBrush(Color.FromRgb(220, 227, 236)); // #DCE3EC
            res["BgCapsule"]          = new SolidColorBrush(Color.FromRgb(233, 238, 245)); // #E9EEF5
            res["BgGrid"]             = new SolidColorBrush(Color.FromRgb(242, 245, 249)); // #F2F5F9
            res["BgGridAlt"]          = new SolidColorBrush(Color.FromRgb(231, 237, 245)); // #E7EDF5
            res["BgHeader"]           = new SolidColorBrush(Color.FromRgb(216, 224, 236)); // #D8E0EC
            res["GridLineBrush"]      = new SolidColorBrush(Color.FromRgb(186, 198, 214)); // #BAC6D6
            res["BgPanel"]            = new SolidColorBrush(Color.FromRgb(233, 238, 245)); // #E9EEF5
            res["BgTile"]             = new SolidColorBrush(Color.FromRgb(244, 247, 251)); // #F4F7FB
            res["BgRail"]             = new SolidColorBrush(Color.FromRgb(222, 229, 239)); // #DEE5EF
            res["BgDrawer"]           = new SolidColorBrush(Color.FromRgb(228, 234, 242)); // #E4EAF2
            res["BgCard"]             = new SolidColorBrush(Color.FromRgb(241, 245, 249)); // #F1F5F9
            res["BgCardHeader"]       = new SolidColorBrush(Color.FromRgb(222, 230, 240)); // #DEE6F0
            res["BgCardSub"]          = new SolidColorBrush(Color.FromRgb(232, 238, 246)); // #E8EEF6
            res["BorderSubtle"]       = new SolidColorBrush(Color.FromRgb(176, 190, 208)); // #B0BED0
            res["TextPrimary"]        = new SolidColorBrush(Color.FromRgb(15, 23, 42));    // #0F172A
            res["TextMuted"]          = new SolidColorBrush(Color.FromRgb(71, 85, 105));   // #475569
            res["TextHeaderAccent"]   = new SolidColorBrush(Color.FromRgb(30, 41, 59));    // #1E293B
            res["TextAccentWarm"]     = new SolidColorBrush(Color.FromRgb(180, 83, 9));    // #B45309
            res["AccentLogoBrush"]    = new SolidColorBrush(Color.FromRgb(146, 64, 14));   // #92400E
            res["AccentTrimBrush"]    = new SolidColorBrush(Color.FromRgb(21, 128, 61));   // #15803D
            res["TileElapsedFg"]      = new SolidColorBrush(Color.FromRgb(21, 128, 61));   // Broadcast Emerald
            res["TileElapsedSubFg"]   = new SolidColorBrush(Color.FromRgb(20, 83, 45));
            res["TileElapsedBorder"]  = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            res["TileRemainingFg"]    = new SolidColorBrush(Color.FromRgb(180, 83, 9));    // Rich Amber
            res["TileRemainingSubFg"] = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            res["TileRemainingBorder"]= new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["TileNeutralFg"]      = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            res["TileMissingFg"]      = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            res["TileMissingBorder"]  = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            res["TileWarnFg"]         = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            res["TileWarnBorder"]     = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["BannerWarnBg"]       = new SolidColorBrush(Color.FromRgb(254, 243, 199));
            res["BannerWarnBorder"]   = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["BannerWarnFg"]       = new SolidColorBrush(Color.FromRgb(146, 64, 14));
            res["StatusOkFg"]         = new SolidColorBrush(Color.FromRgb(21, 128, 61));
            res["StatusErrFg"]        = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            res["BtnBg"]              = new SolidColorBrush(Color.FromRgb(233, 239, 247)); // #E9EFF7
            res["BtnBorder"]          = new SolidColorBrush(Color.FromRgb(169, 184, 204)); // #A9B8CC
            res["BtnHoverBg"]         = new SolidColorBrush(Color.FromRgb(214, 225, 239)); // #D6E1EF
            res["InputBg"]            = new SolidColorBrush(Color.FromRgb(255, 255, 255)); // #FFFFFF

            // Soft Vibrant Tinted Light KPI Cards & Pills
            res["KpiElapsedBg"]       = new LinearGradientBrush(Color.FromRgb(220, 252, 231), Color.FromRgb(240, 253, 244), 90);
            res["KpiElapsedBorder"]   = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            res["KpiElapsedTitleFg"]  = new SolidColorBrush(Color.FromRgb(21, 128, 61));
            res["KpiRemainingBg"]     = new LinearGradientBrush(Color.FromRgb(254, 243, 199), Color.FromRgb(255, 251, 235), 90);
            res["KpiRemainingBorder"] = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["KpiRemainingTitleFg"]= new SolidColorBrush(Color.FromRgb(180, 83, 9));
            res["KpiBreakBg"]         = new LinearGradientBrush(Color.FromRgb(255, 237, 213), Color.FromRgb(255, 247, 237), 90);
            res["KpiBreakBorder"]     = new SolidColorBrush(Color.FromRgb(234, 88, 12));
            res["KpiBreakTitleFg"]    = new SolidColorBrush(Color.FromRgb(194, 65, 12));
            res["KpiProgramBg"]       = new LinearGradientBrush(Color.FromRgb(224, 242, 254), Color.FromRgb(240, 249, 255), 90);
            res["KpiProgramBorder"]   = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            res["KpiProgramTitleFg"]  = new SolidColorBrush(Color.FromRgb(3, 105, 161));
            res["KpiTotalBg"]         = new LinearGradientBrush(Color.FromRgb(224, 231, 255), Color.FromRgb(238, 242, 255), 90);
            res["KpiTotalBorder"]     = new SolidColorBrush(Color.FromRgb(79, 70, 229));
            res["KpiTotalTitleFg"]    = new SolidColorBrush(Color.FromRgb(55, 48, 163));
            res["KpiClockBg"]         = new LinearGradientBrush(Color.FromRgb(241, 245, 249), Color.FromRgb(248, 250, 252), 90);
            res["KpiClockBorder"]     = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            res["ConnPillBg"]         = new SolidColorBrush(Color.FromRgb(220, 252, 231));
            res["ConnPillBorder"]     = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            res["DskTagBg"]           = new SolidColorBrush(Color.FromRgb(219, 228, 240));
            res["DangerSoftBg"]       = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            res["DangerSoftBorder"]   = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            res["DangerSoftFg"]       = new SolidColorBrush(Color.FromRgb(185, 28, 28));
        }
        else
        {
            // MIDNIGHT BROADCAST GLASS (Rich Color-Tinted Dark Navy MCR)
            res["BgDeep"]             = new SolidColorBrush(Color.FromRgb(10, 16, 27));    // #0A101B
            res["BgTopBar"]           = new SolidColorBrush(Color.FromRgb(15, 23, 38));    // #0F1726
            res["BgToolbar"]          = new SolidColorBrush(Color.FromRgb(13, 20, 34));    // #0D1422
            res["BgCapsule"]          = new SolidColorBrush(Color.FromRgb(19, 29, 46));    // #131D2E
            res["BgGrid"]             = new SolidColorBrush(Color.FromRgb(15, 23, 38));    // #0F1726
            res["BgGridAlt"]          = new SolidColorBrush(Color.FromRgb(19, 29, 47));    // #131D2F
            res["BgHeader"]           = new SolidColorBrush(Color.FromRgb(22, 34, 54));    // #162236
            res["GridLineBrush"]      = new SolidColorBrush(Color.FromRgb(29, 43, 66));    // #1D2B42
            res["BgPanel"]            = new SolidColorBrush(Color.FromRgb(15, 23, 38));    // #0F1726
            res["BgTile"]             = new SolidColorBrush(Color.FromRgb(18, 27, 43));    // #121B2B
            res["BgRail"]             = new SolidColorBrush(Color.FromRgb(12, 19, 32));    // #0C1320
            res["BgDrawer"]           = new SolidColorBrush(Color.FromRgb(14, 22, 36));    // #0E1624
            res["BgCard"]             = new SolidColorBrush(Color.FromRgb(19, 28, 46));    // #131C2E
            res["BgCardHeader"]       = new SolidColorBrush(Color.FromRgb(24, 36, 58));    // #18243A
            res["BgCardSub"]          = new SolidColorBrush(Color.FromRgb(14, 22, 36));    // #0E1624
            res["BorderSubtle"]       = new SolidColorBrush(Color.FromRgb(32, 48, 74));    // #20304A
            res["TextPrimary"]        = new SolidColorBrush(Color.FromRgb(241, 245, 249)); // #F1F5F9
            res["TextMuted"]          = new SolidColorBrush(Color.FromRgb(143, 163, 191)); // #8FA3BF
            res["TextHeaderAccent"]   = new SolidColorBrush(Color.FromRgb(203, 213, 225)); // #CBD5E1
            res["TextAccentWarm"]     = new SolidColorBrush(Color.FromRgb(245, 158, 11));  // #F59E0B
            res["AccentLogoBrush"]    = new SolidColorBrush(Color.FromRgb(226, 185, 87));  // #E2B957
            res["AccentTrimBrush"]    = new SolidColorBrush(Color.FromRgb(74, 222, 128));  // #4ADE80
            res["TileElapsedFg"]      = new SolidColorBrush(Color.FromRgb(74, 222, 128));  // Luminous Emerald
            res["TileElapsedSubFg"]   = new SolidColorBrush(Color.FromRgb(134, 239, 172));
            res["TileElapsedBorder"]  = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            res["TileRemainingFg"]    = new SolidColorBrush(Color.FromRgb(251, 191, 36));  // Warm Gold
            res["TileRemainingSubFg"] = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            res["TileRemainingBorder"]= new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["TileNeutralFg"]      = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            res["TileMissingFg"]      = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            res["TileMissingBorder"]  = new SolidColorBrush(Color.FromRgb(127, 29, 29));
            res["TileWarnFg"]         = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            res["TileWarnBorder"]     = new SolidColorBrush(Color.FromRgb(146, 64, 14));
            res["BannerWarnBg"]       = new SolidColorBrush(Color.FromRgb(43, 33, 18));
            res["BannerWarnBorder"]   = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["BannerWarnFg"]       = new SolidColorBrush(Color.FromRgb(253, 230, 138));
            res["StatusOkFg"]         = new SolidColorBrush(Color.FromRgb(74, 222, 128));
            res["StatusErrFg"]        = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            res["BtnBg"]              = new SolidColorBrush(Color.FromRgb(25, 36, 54));    // #192436
            res["BtnBorder"]          = new SolidColorBrush(Color.FromRgb(43, 60, 86));    // #2B3C56
            res["BtnHoverBg"]         = new SolidColorBrush(Color.FromRgb(35, 51, 77));    // #23334D
            res["InputBg"]            = new SolidColorBrush(Color.FromRgb(10, 16, 26));    // #0A101A

            // Rich Color-Tinted Dark KPI Cards & Pills
            res["KpiElapsedBg"]       = new LinearGradientBrush(Color.FromRgb(12, 41, 30), Color.FromRgb(16, 27, 43), 90);
            res["KpiElapsedBorder"]   = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            res["KpiElapsedTitleFg"]  = new SolidColorBrush(Color.FromRgb(134, 239, 172));
            res["KpiRemainingBg"]     = new LinearGradientBrush(Color.FromRgb(36, 26, 15), Color.FromRgb(17, 26, 42), 90);
            res["KpiRemainingBorder"] = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            res["KpiRemainingTitleFg"]= new SolidColorBrush(Color.FromRgb(251, 191, 36));
            res["KpiBreakBg"]         = new LinearGradientBrush(Color.FromRgb(38, 22, 16), Color.FromRgb(17, 26, 42), 90);
            res["KpiBreakBorder"]     = new SolidColorBrush(Color.FromRgb(234, 88, 12));
            res["KpiBreakTitleFg"]    = new SolidColorBrush(Color.FromRgb(251, 146, 60));
            res["KpiProgramBg"]       = new LinearGradientBrush(Color.FromRgb(13, 33, 56), Color.FromRgb(17, 26, 42), 90);
            res["KpiProgramBorder"]   = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            res["KpiProgramTitleFg"]  = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            res["KpiTotalBg"]         = new LinearGradientBrush(Color.FromRgb(22, 26, 54), Color.FromRgb(17, 26, 42), 90);
            res["KpiTotalBorder"]     = new SolidColorBrush(Color.FromRgb(79, 70, 229));
            res["KpiTotalTitleFg"]    = new SolidColorBrush(Color.FromRgb(165, 180, 252));
            res["KpiClockBg"]         = new LinearGradientBrush(Color.FromRgb(19, 30, 48), Color.FromRgb(15, 23, 38), 90);
            res["KpiClockBorder"]     = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            res["ConnPillBg"]         = new SolidColorBrush(Color.FromRgb(13, 38, 29));
            res["ConnPillBorder"]     = new SolidColorBrush(Color.FromRgb(31, 94, 63));
            res["DskTagBg"]           = new SolidColorBrush(Color.FromRgb(11, 17, 28));
            res["DangerSoftBg"]       = new SolidColorBrush(Color.FromRgb(42, 22, 29));
            res["DangerSoftBorder"]   = new SolidColorBrush(Color.FromRgb(127, 29, 29));
            res["DangerSoftFg"]       = new SolidColorBrush(Color.FromRgb(252, 165, 165));
        }

        ThemeDarkBtn.Background = light ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(37, 99, 235));
        ThemeDarkBtn.Foreground = light ? (Brush)res["TextPrimary"] : Brushes.White;
        ThemeLightBtn.Background = light ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : Brushes.Transparent;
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
        TransferQueueGrid.Items.Refresh();
        TransferLogsGrid.Items.Refresh();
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
        if (_lastGraphicsSummary != null) UpdateCgTallyButtons(_lastGraphicsSummary);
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

        LangTrBtn.Background = en ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(37, 99, 235));
        LangEnBtn.Background = en ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : Brushes.Transparent;

        Title = en
            ? $"{_settings.ChannelName} — Broadcast Playout MCR Controller"
            : $"{_settings.ChannelName} — Yayın Playout Kontrol Merkezi";

        // 8 LCD Timing Tiles
        LblTileElapsed.Text = en ? "Elapsed" : "Geçen Süre";
        LblTileRemaining.Text = en ? "Remaining" : "Kalan Süre";
        LblTileRundownTotal.Text = en ? "Rundown Total" : "Akış Toplamı";
        LblTileRundownEnd.Text = en ? "Rundown End" : "Akış Bitişi";
        LblTileBreakRem.Text = en ? "Break Remaining" : "Reklama Kalan";
        LblTileProgramRem.Text = en ? "Next Program" : "Programa Kalan";
        LblTileNextMissing.Text = en ? "Next Missing" : "Sonraki Eksik";
        LblTileNextWarning.Text = en ? "Next Warning" : "Sonraki Uyarı";
        LblTileCurrentTime.Text = en ? "Current Time" : "Güncel Saat";

        LblBroadcastMonitorTitle.Text = en ? "LIVE PROGRAM MONITOR (ISOLATED)" : "CANLI PROGRAM MONİTÖRÜ (YAYINDAN BAĞIMSIZ)";
        ToggleProgramMonitorBtn.Content = _programMonitorOpen
            ? (en ? "⏹ Close Screen" : "⏹ Ekranı Kapat")
            : (en ? "📺 Live Screen" : "📺 Canlı Ekran");
        LblTileBreakRem.Text = en ? "📢 Break" : "📢 Reklama";
        LblTileProgramRem.Text = en ? "📚 Program" : "📚 Programa";

        // Bottom Executive Transport Dock & Rundown Header
        BtnTransportPlay.Content = en ? "▶   Play" : "▶   Oynat";
        BtnTransportPause.Content = en ? "⏸   Pause" : "⏸   Duraklat";
        BtnTransportNext.Content = en ? "⏭   Next" : "⏭   Sonraki";
        BtnTransportStop.Content = en ? "■   Stop" : "■   Durdur";
        BtnTransportCue.ToolTip = en ? "CUE — Queue selected item as next to air" : "CUE — Seçili satırı sıradaki (kafaya al) olarak hazırla";
        BtnTransportPlay.ToolTip = en ? "PLAY — Start / resume playback" : "OYNAT — Yayını başlat / devam ettir";
        BtnTransportPause.ToolTip = en ? "HOLD / PAUSE — Freeze current frame" : "DURAKLAT — Görüntüyü dondur";
        BtnTransportNext.ToolTip = en ? "TAKE NEXT — Switch immediately to cued/next item" : "SONRAKİ — Hazırlanan (CUE) / sıradaki klibe anında geç";
        BtnTransportJump.ToolTip = en ? "JUMP — Immediately air selected item" : "ATLA (JUMP) — Seçili satırı hemen yayına al";
        BtnTransportStop.ToolTip = en ? "STOP — Stop playback" : "DURDUR — Yayını durdur";

        BtnCut.Content = "✂";
        BtnCopy.Content = "📋";
        BtnPaste.Content = "📌";
        BtnInsertLive.Content = en ? "((•))  Add Live" : "((•))  Canlı Ekle";
        BtnToggleMark.Content = en ? "🔖  Mark" : "🔖  İşaretle";
        BtnGoToOnAir.Content = en ? "🎯  Go to On-Air" : "🎯  Yayına Git";
        LblMarkCountdownTitle.Text = en ? "🔖 TIME TO MARK" : "🔖 İŞARETE KALAN (MARK)";
        BtnGoToMark.Content = en ? "🎯 Go to Mark" : "🎯 İşarete Git";
        BtnClearMarks.Content = en ? "✕ Clear Mark" : "✕ İşareti Kaldır";

        LiveOverrideBtn.Content = _liveOverrideActive
            ? (en ? "🔴 LIVE — EXIT" : "🔴 Canlı — Çık")
            : (en ? "🔴 Live (SDI)" : "🔴 Canlı (SDI)");
        LiveOverrideBtn.ToolTip = en
            ? "LIVE OVERRIDE — Temporarily bypass playlist and route SDI Input directly to SDI 1 On-Air (confirmation required)"
            : "CANLI YAYIN (OVERRIDE) — Akışı geçici olarak ezip SDI girişini anında yayına verir (onay ister)";
        EmergencySlateBtn.Content = _emergencySlateActive
            ? (en ? "🚨 SLATE — OFF" : "🚨 Acil — Kapat")
            : (en ? "🚨 Emergency" : "🚨 Acil (Intro)");
        EmergencySlateBtn.ToolTip = en
            ? "EMERGENCY SLATE — Immediately cut program to failsafe intro loop (confirmation required)"
            : "ACİL EKRAN (INTRO) — Yayını anında kesip güvenli acil durum dolgusuna (Semerkand intro) geçer (onay ister)";
        BtnLoadPlaylist.Content = en ? "📅 Daily List" : "📅 Günlük Liste";
        BtnVerifyFiles.Content = en ? "✓ Check" : "✓ Kontrol Et";
        BtnColumns.Content = en ? "||| Columns" : "||| Sütunlar";
        BtnClearDone.Content = en ? "🧹 Done" : "🧹 Bitenler";
        BtnClearPlaylist.Content = en ? "🗑 Clear" : "🗑 Temizle";

        // Rundown DataGrid Column Headers (Crisp, Never-Clipping Broadcast Headers)
        ColNo.Header = en ? "#" : "Sıra";
        ColStatus.Header = en ? "Symbol" : "Simge";
        ColStartTime.Header = en ? "Start" : "Başlangıç";
        ColP1.Header = "Port 1";
        ColSee.Header = en ? "Status" : "Durum";
        ColName.Header = en ? "Program / Clip Name" : "Program / Klip Adı";
        ColFileId.Header = en ? "File Identifier" : "Dosya Kimliği";
        ColTrimIn.Header = en ? "Trim In" : "Trim Giriş";
        ColTrimOut.Header = en ? "Trim Out" : "Trim Çıkış";
        ColDuration.Header = en ? "Duration" : "Süre";
        ColLogo.Header = "Logo";
        ApplySavedColumnVisibility();

        // Context Menu
        CtxGoToOnAir.Header = en ? "🎯 Go to Playing Clip (Ctrl+G)" : "🎯 Oynayan Klibe Git (Ctrl+G)";
        CtxToggleMark.Header = en ? "🔖 Mark for Countdown (Ctrl+M)" : "🔖 İşaretle (Mark / Kalan Süre) — Ctrl+M";
        CtxCopy.Header = en ? "📋 Copy (Ctrl+C)" : "📋 Kopyala (Ctrl+C)";
        CtxPaste.Header = en ? "📌 Paste (Ctrl+V)" : "📌 Yapıştır (Ctrl+V)";
        CtxDelete.Header = en ? "🗑 Delete (Del)" : "🗑 Sil (Del)";
        CtxInsertLive.Header = en ? "🔴 Add Live (SDI)" : "🔴 Canlı Yayın (LIVE) Ekle";
        CtxTransferClip.Header = en ? "🚀 Transfer Selected File to 206" : "🚀 Seçili Dosyayı Transfer Et";
        if (CtxTransferAllMissing != null)
            CtxTransferAllMissing.Header = en ? "📦 Transfer All Missing in Rundown" : "📦 Listedeki Tüm Eksikleri Otomatik Çek";
        CtxPreviewClip.Header = en ? "🎬 Preview & Trim Clip" : "🎬 Ön İzle & Trim Yap";
        CtxProps.Header = en ? "📋 Properties" : "📋 Özellikleri Aç";
        CtxCue.Header = en ? "▼ CUE as Next Item" : "▼ Sıradaki Olarak CUE Et (Kafaya Al)";
        CtxJump.Header = en ? "↪ JUMP to This Item (On-Air Now)" : "↪ Bu Satıra JUMP (Hemen Yayına Al)";
        CtxCut.Header = en ? "✂ Cut (Ctrl+X)" : "✂ Kes (Ctrl+X)";
        CtxLogoNormal.Header = en ? "🖼 Assign Logo: NORMAL" : "🖼 Logo Ata: NORMAL";
        CtxLogoCanli.Header = en ? "🖼 Assign Logo: LIVE" : "🖼 Logo Ata: CANLI";
        CtxLogoReklam.Header = en ? "🖼 Assign Logo: COMMERCIAL" : "🖼 Logo Ata: REKLAM";
        CtxLogoTekrar.Header = en ? "🖼 Assign Logo: REPEAT" : "🖼 Logo Ata: TEKRAR";
        CtxLogoOff.Header = en ? "🚫 Turn Logo OFF" : "🚫 Logo Kapat (OFF)";
        CtxLogoClear.Header = en ? "↺ Clear Logo Rule" : "↺ Logo Kuralını Temizle";
        CtxMoveUp.Header = en ? "▲ Move Up" : "▲ Yukarı Taşı";
        CtxMoveDown.Header = en ? "▼ Move Down" : "▼ Aşağı Taşı";

        // Far-Right Rail Labels
        LblRailDailySync.Text = en ? "Daily" : "Liste";
        LblRailTransfers.Text = en ? "Transfers" : "Transfer";
        LblRailLogo.Text = "Logo";
        LblRailBanner.Text = en ? "Banner" : "Bant";
        LblRailSubtitle.Text = en ? "Subtitle" : "Altyazı";
        LblRailSearch.Text = en ? "Search" : "Arama";
        LblRailClock.Text = en ? "Clock" : "Saat";
        LblRailImsakiye.Text = en ? "HTML" : "İmsakiye";
        LblRailClipPlayer.Text = en ? "Preview" : "Ön İzle";
        LblRailProps.Text = en ? "Props" : "Özellik";
        LblRailSettings.Text = en ? "Settings" : "Ayarlar";

        // Bottom Row Color Legend
        LegOnAir.Text = en ? "On-Air" : "Yayında";
        LegCued.Text = en ? "Cued (Next)" : "Sıradaki (Kafa)";
        LegLive.Text = en ? "Live / Emergency" : "Canlı (LIVE) / Acil";
        LegError.Text = en ? "Error / Missing" : "Hata / Eksik";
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
                            _autoReturnLogoSnapshots[newId] = (nextItem.Id, nextItem.LogoFile ?? "");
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

        var snapshot = _playlist.ToList();
        foreach (var it in movable)
        {
            await RestoreAutoReturnLogoForRemovedLiveAsync(it, snapshot);
            await _rpc.CallAsync("playlist.remove", new { item_id = it.Id });
        }
        await RefreshPlaylistAsync();
        BottomStatusLeft.Text = IsEnglish
            ? $"Cut {movable.Count} item(s). Press Ctrl+V to paste below selection."
            : $"{movable.Count} satır kesildi. Yapıştırmak için hedef satırı seçip Ctrl+V basın.";
    }

    private async Task RestoreAutoReturnLogoForRemovedLiveAsync(PlaylistItemDto removedItem, List<PlaylistItemDto> playlistSnapshot)
    {
        if (removedItem.Type != "LIVE" || !_rpc.IsConnected) return;

        // 1. Exact snapshot captured when this LIVE row was inserted in the current session
        if (_autoReturnLogoSnapshots.Remove(removedItem.Id, out var snap))
        {
            await _rpc.CallAsync("playlist.update_item", new
            {
                item_id = snap.NextItemId,
                logo_file = snap.PreviousLogoFile
            });
            _ctrlLog.Info("Operator", $"Canlı satır silindi — sonraki klibin otomatik logosu eski haline döndürüldü.");
            return;
        }

        // 2. Fallback after Controller restart: if the row right after the deleted LIVE has the auto-assigned
        // default Normal logo while surrounding normal rows don't carry an explicit logo, clear it back to ""
        int idx = playlistSnapshot.FindIndex(x => x.Id == removedItem.Id);
        if (idx >= 0 && idx + 1 < playlistSnapshot.Count)
        {
            var nextItem = playlistSnapshot[idx + 1];
            if (nextItem.Type != "LIVE" &&
                !nextItem.IsCommercialItem &&
                string.Equals(nextItem.LogoFile, "Semerkand_Tv_Logo_Corner_HD.mov", StringComparison.OrdinalIgnoreCase))
            {
                bool prevHadEmpty = idx > 0 && string.IsNullOrWhiteSpace(playlistSnapshot[idx - 1].LogoFile);
                bool afterNextEmpty = idx + 2 < playlistSnapshot.Count && string.IsNullOrWhiteSpace(playlistSnapshot[idx + 2].LogoFile);
                if (prevHadEmpty || afterNextEmpty)
                {
                    await _rpc.CallAsync("playlist.update_item", new { item_id = nextItem.Id, logo_file = "" });
                    _ctrlLog.Info("Operator", $"Canlı satır silindi — '{nextItem.NameText}' otomatik dönüş logosu temizlendi.");
                }
            }
        }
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
