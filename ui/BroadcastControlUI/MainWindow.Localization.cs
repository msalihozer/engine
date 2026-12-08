using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BroadcastControlUI.Models;

namespace BroadcastControlUI;

public partial class MainWindow
{
    private readonly List<PlaylistItemDto> _clipboardItems = new();
    private bool IsEnglish => string.Equals(_settings.Language, "EN", StringComparison.OrdinalIgnoreCase);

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
        EmergencySlateBtn.Content = en ? "SLATE" : "ACİL";
        BtnLoadPlaylist.Content = en ? "📂 Load List" : "📂 Liste Yükle";
        BtnVerifyFiles.Content = en ? "✓ Check" : "✓ Kontrol Et";
        BtnClearPlaylist.Content = en ? "🗑 Clear" : "🗑 Temizle";

        // Rundown DataGrid Column Headers
        ColNo.Header = "No";
        ColStatus.Header = en ? "S." : "Durum";
        ColStartTime.Header = en ? "Start Time" : "Başlangıç";
        ColP1.Header = "P1";
        ColSee.Header = en ? "SEE" : "Kontrol";
        ColName.Header = en ? "Name" : "Program / Klip Adı";
        ColFileId.Header = en ? "ID" : "Dosya ID";
        ColTrimIn.Header = en ? "Trim In" : "Giriş (In)";
        ColTrimOut.Header = en ? "Trim Out" : "Çıkış (Out)";
        ColDuration.Header = en ? "Duration" : "Süre";
        ColLogo.Header = "Logo";

        // Context Menu
        CtxGoToOnAir.Header = en ? "🎯 Go to On-Air Item (Ctrl+G)" : "🎯 Yayındaki Öğeye Git (Ctrl+G)";
        CtxCue.Header = en ? "▼ CUE as Next Item" : "▼ Sıradaki Olarak CUE Et (Kafaya Al)";
        CtxJump.Header = en ? "↪ JUMP to This Item (On-Air Now)" : "↪ Bu Satıra JUMP (Hemen Yayına Al)";
        CtxInsertLive.Header = en ? "📡 Insert LIVE Below Selection" : "📡 Altına Canlı Yayın (LIVE) Ekle";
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
        LegReady.Text = en ? "Ready" : "Hazır";
        LegError.Text = en ? "Error" : "Hata";
        LegMissing.Text = en ? "Missing" : "Bulunmayan";
        LegDone.Text = en ? "Done" : "Bitti";

        // Update screen-fit responsive right dock width on smaller displays
        if (ActualWidth > 0 && ActualWidth < 1250 && _lastDockWidth > 380)
        {
            _lastDockWidth = 370;
        }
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
            }
            await RefreshPlaylistAsync();
            _ctrlLog.Info("Operator", $"Canlı yayın (LIVE) eklendi: {dlg.LiveTitle} (sıra #{targetIdx + 1})");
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
