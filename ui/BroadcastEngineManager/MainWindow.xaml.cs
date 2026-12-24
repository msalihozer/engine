using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BroadcastEngineManager.Services;
using Microsoft.Win32;

namespace BroadcastEngineManager;

public sealed class SessionRow
{
    public long Id { get; set; }
    public string ClientName { get; set; } = "";
    public string RemoteIp { get; set; } = "";
    public int RemotePort { get; set; }
    public string ConnectedAt { get; set; } = "";
    public string LastMethod { get; set; } = "";
    public long CommandCount { get; set; }
    public bool IsSelf { get; set; }
    public bool IsAudioStream { get; set; }
    public string RoleTag => IsSelf ? "Bu Panel" : (IsAudioStream ? "Ses Monitör" : "Kontrol");
}

public sealed class LogRow
{
    public string Timestamp { get; set; } = "";
    public string Level { get; set; } = "";
    public string Component { get; set; } = "";
    public string Message { get; set; } = "";
}

public partial class MainWindow : Window
{
    private readonly EngineRpcClient _rpc = new();
    private ManagerSettings _settings;
    private readonly DispatcherTimer _pollTimer;
    private readonly ObservableCollection<SessionRow> _sessions = new();
    private readonly List<LogRow> _allLogs = new();
    private readonly ObservableCollection<LogRow> _filteredLogs = new();

    private string _activeChannel = "hd";
    private bool _controlLocked;
    private bool _isPolling;
    private bool _configLoadedOnce;

    public MainWindow()
    {
        InitializeComponent();
        _settings = ManagerSettings.Load();
        SessionsGrid.ItemsSource = _sessions;
        LogsGrid.ItemsSource = _filteredLogs;

        ApplyTheme(_settings.IsDarkTheme);
        LoadProfileFieldsToUi();

        _activeChannel = App.InitialChannel;
        SelectChannelProfile(_activeChannel, connectNow: false);

        if (!string.IsNullOrWhiteSpace(App.OverrideHost))
            TopHostBox.Text = App.OverrideHost;
        if (App.OverridePort.HasValue)
            TopPortBox.Text = App.OverridePort.Value.ToString();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _pollTimer.Tick += async (_, _) => await PollTickAsync();

        Loaded += async (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            RefreshLocalServiceStatus();
            RefreshAllChannelCards();
            ScanUpdateVersions();
            await ConnectAndRefreshAsync();
            _ = TestInfrastructureConnectionsAsync();
            _pollTimer.Start();
        };

        Closing += (_, _) =>
        {
            _pollTimer.Stop();
            _rpc.Dispose();
        };
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (ChannelsControlGrid != null)
            ChannelsControlGrid.Columns = width >= 1060 ? 3 : (width >= 720 ? 2 : 1);

        if (TopologyGrid != null)
            TopologyGrid.Columns = width >= 1100 ? 3 : (width >= 740 ? 2 : 1);

        if (EngineConfigGrid != null)
            EngineConfigGrid.Columns = width >= 960 ? 2 : 1;

        if (ProfileGrid != null)
            ProfileGrid.Columns = width >= 960 ? 2 : 1;

        if (KpiGrid != null)
            KpiGrid.Columns = width >= 1150 ? 6 : (width >= 740 ? 3 : 2);
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.D1 || e.Key == Key.NumPad1) { MainTabs.SelectedIndex = 0; e.Handled = true; return; }
            if (e.Key == Key.D2 || e.Key == Key.NumPad2) { MainTabs.SelectedIndex = 1; e.Handled = true; return; }
            if (e.Key == Key.D3 || e.Key == Key.NumPad3) { MainTabs.SelectedIndex = 2; e.Handled = true; return; }
            if (e.Key == Key.D4 || e.Key == Key.NumPad4) { MainTabs.SelectedIndex = 3; e.Handled = true; return; }
            if (e.Key == Key.D5 || e.Key == Key.NumPad5) { MainTabs.SelectedIndex = 4; e.Handled = true; return; }
            if (e.Key == Key.S)
            {
                e.Handled = true;
                if (MainTabs.SelectedIndex == 2)
                    await SaveEngineConfigAsync();
                else if (MainTabs.SelectedIndex == 3)
                    SaveManagerProfile();
                return;
            }
        }

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            if (MainTabs.SelectedIndex == 0)
            {
                RefreshAllChannelCards();
                ScanUpdateVersions();
            }
            else if (MainTabs.SelectedIndex == 1)
            {
                await RefreshStatusAndSessionsAsync();
                await TestInfrastructureConnectionsAsync();
            }
            else if (MainTabs.SelectedIndex == 2)
            {
                await LoadEngineConfigAsync();
            }
            else if (MainTabs.SelectedIndex == 4)
            {
                await RefreshLogsAsync();
            }
            SetFooter("Aktif sekme yenilendi (F5).");
        }
    }

    private async void TopConnectBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectAndRefreshAsync();
        }
    }

    private async void SessionsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            await DisconnectSelectedSessionAsync();
        }
    }

    private void ApplyTheme(bool dark)
    {
        _settings.IsDarkTheme = dark;
        var res = Application.Current.Resources;
        if (dark)
        {
            res["AppBgBrush"] = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            res["SurfaceBrush"] = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
            res["SurfaceAltBrush"] = new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x33));
            res["BorderBrush"] = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            res["TextPrimaryBrush"] = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            res["TextMutedBrush"] = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            res["InputBgBrush"] = new SolidColorBrush(Color.FromRgb(0x0B, 0x12, 0x20));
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

    private void SelectChannelProfile(string channel, bool connectNow)
    {
        _activeChannel = channel is "way" or "reji" ? channel : "hd";
        bool isHd = _activeChannel == "hd";
        bool isWay = _activeChannel == "way";
        bool isReji = _activeChannel == "reji";

        HeaderTitleText.Text = isReji ? "SEMERKAND REJİ ENGINE" : (isWay ? "SEMERKAND WAY ENGINE" : "SEMERKAND HD ENGINE");
        Title = isReji
            ? "Semerkand REJİ — Broadcast Engine Yönetim Merkezi"
            : (isWay ? "Semerkand WAY — Broadcast Engine Yönetim Merkezi" : "Semerkand HD — Broadcast Engine Yönetim Merkezi");

        TopHostBox.Text = isReji ? _settings.RejiEngineHost : (isWay ? _settings.WayEngineHost : _settings.HdEngineHost);
        TopPortBox.Text = (isReji ? _settings.RejiEnginePort : (isWay ? _settings.WayEnginePort : _settings.HdEnginePort)).ToString();

        var ghostBg = (Brush)Application.Current.Resources["SurfaceAltBrush"];
        var ghostFg = (Brush)Application.Current.Resources["TextPrimaryBrush"];

        BtnSelectHd.Background = isHd ? new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)) : ghostBg;
        BtnSelectHd.Foreground = isHd ? Brushes.White : ghostFg;

        BtnSelectWay.Background = isWay ? new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED)) : ghostBg;
        BtnSelectWay.Foreground = isWay ? Brushes.White : ghostFg;

        BtnSelectReji.Background = isReji ? new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)) : ghostBg;
        BtnSelectReji.Foreground = isReji ? Brushes.White : ghostFg;

        try
        {
            string icoUri = isWay
                ? "pack://application:,,,/Assets/way_eng.ico"
                : "pack://application:,,,/Assets/hd_eng.ico";
            var bmp = new BitmapImage(new Uri(icoUri));
            BrandIconImage.Source = bmp;
            Icon = bmp;
        }
        catch { }

        _configLoadedOnce = false;
        RefreshLocalServiceStatus();
        if (connectNow)
        {
            _ = ConnectAndRefreshAsync();
        }
    }

    private string CurrentServiceName => _activeChannel switch
    {
        "way" => _settings.WayServiceName,
        "reji" => _settings.RejiServiceName,
        _ => _settings.HdServiceName
    };

    private async Task ConnectAndRefreshAsync()
    {
        string host = TopHostBox.Text.Trim();
        if (!int.TryParse(TopPortBox.Text.Trim(), out int port) || port < 1 || port > 65535)
        {
            SetFooter("Geçersiz port numarası!");
            return;
        }

        SetFooter($"Bağlanılıyor: {host}:{port}...");
        bool ok = await _rpc.ConnectAsync(host, port, 2000);
        if (!ok)
        {
            UpdateConnectionBadge(false, "ÇEVRİMDIŞI");
            SetFooter($"Engine erişilemiyor ({host}:{port}). Servisin çalıştığından ve güvenlik duvarının açık olduğundan emin olun.");
            return;
        }

        await _rpc.CallAsync("system.hello", new
        {
            client_name = $"EngineManager ({_settings.OperatorName}@{Environment.MachineName})"
        });

        UpdateConnectionBadge(true, "BAĞLI");
        SetFooter($"Bağlandı: {host}:{port}");
        await RefreshStatusAndSessionsAsync();
        await LoadEngineConfigAsync();
        await RefreshLogsAsync();
    }

    private async Task PollTickAsync()
    {
        if (_isPolling) return;
        _isPolling = true;
        try
        {
            RefreshLocalServiceStatus();
            if (!_rpc.IsConnected)
            {
                string host = TopHostBox.Text.Trim();
                if (int.TryParse(TopPortBox.Text.Trim(), out int port))
                {
                    if (await _rpc.ConnectAsync(host, port, 1200))
                    {
                        await _rpc.CallAsync("system.hello", new
                        {
                            client_name = $"EngineManager ({_settings.OperatorName}@{Environment.MachineName})"
                        });
                        if (!_configLoadedOnce) await LoadEngineConfigAsync();
                    }
                }
            }

            if (_rpc.IsConnected)
            {
                await RefreshStatusAndSessionsAsync();
            }
            else
            {
                UpdateConnectionBadge(false, "ÇEVRİMDIŞI");
            }
        }
        finally
        {
            _isPolling = false;
        }
    }

    private async Task RefreshStatusAndSessionsAsync()
    {
        var stResp = await _rpc.CallAsync("system.get_status");
        if (!stResp.Ok)
        {
            UpdateConnectionBadge(false, "BAĞLANTI KOPTU");
            return;
        }

        var r = stResp.Result;
        string transport = GetStr(r, "transport_state", "STOPPED");
        string nodeId = GetStr(r, "node_id", "-");
        string videoStd = GetStr(r, "video_standard", "1080i50");
        string clipsDir = GetStr(r, "clips_directory", "-");
        string activeClip = GetStr(r, "active_item_title", "");
        if (string.IsNullOrWhiteSpace(activeClip)) activeClip = GetStr(r, "active_clip_name", "-");
        bool liveOv = GetBool(r, "live_override");
        bool emerg = GetBool(r, "emergency_slate");
        _controlLocked = GetBool(r, "control_locked");
        int connClients = (int)GetLong(r, "connected_clients");

        string badgeTxt = liveOv ? "CANLI" : (emerg ? "ACİL" : (transport == "PLAYING" ? "YAYINDA" : transport));
        UpdateConnectionBadge(true, badgeTxt);
        UpdateLockUi(_controlLocked);

        KpiTransport.Text = badgeTxt;
        KpiTransport.Foreground = transport == "PLAYING" || liveOv
            ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
            : new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
        KpiActiveClip.Text = string.IsNullOrWhiteSpace(activeClip) ? "Klip yok" : activeClip;
        KpiStandard.Text = videoStd;
        KpiClients.Text = $"Bağlı İstemci: {connClients}";

        long freeB = 0, totalB = 0;
        if (r.TryGetProperty("system", out var sys))
        {
            double cpu = GetDbl(sys, "process_cpu_percent");
            double memMb = GetDbl(sys, "process_ram_mb");
            long upSec = GetLong(sys, "uptime_seconds");
            KpiCpuRam.Text = $"{cpu:F1}% / {memMb:F0} MB";
            KpiUptime.Text = $"Çalışma: {TimeSpan.FromSeconds(upSec):d\\.hh\\:mm\\:ss}";
            freeB = GetLong(sys, "clips_disk_free_bytes");
            totalB = GetLong(sys, "clips_disk_total_bytes");
        }

        long bufDepth = GetLong(r, "playout_buffer_depth");
        long bufCap = GetLong(r, "playout_buffer_capacity");
        KpiBuffer.Text = $"{bufDepth} / {bufCap} kare";

        long underruns = GetLong(r, "underrun_frames");
        long drops = 0, dmaErr = 0;

        if (r.TryGetProperty("hardware", out var hw))
        {
            string hwName = GetStr(hw, "device_name", "AJA");
            bool genlock = GetBool(hw, "genlock_locked");
            string refMode = GetStr(hw, "reference_source_active", "-");
            drops = GetLong(hw, "output_dropped_frames");
            dmaErr = GetLong(hw, "output_bad_xfers");

            KpiGenlock.Text = genlock ? "KİLİTLİ (OK)" : "SERBEST";
            KpiGenlock.Foreground = genlock
                ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
                : new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            KpiCard.Text = hwName;

            TxtConnSdiState.Text = genlock ? "AKTİF / GENLOCK" : "AKTİF";
            BadgeConnSdi.Background = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            TxtConnSdiTarget.Text = $"Kart: {hwName} | Ref: {refMode} | {videoStd}";
        }

        KpiDrops.Text = $"{drops} / {dmaErr} / {underruns}";
        KpiDrops.Foreground = (drops + dmaErr + underruns) > 0
            ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))
            : (Brush)Application.Current.Resources["TextPrimaryBrush"];

        if (totalB > 0)
        {
            double freeGb = freeB / (1024.0 * 1024.0 * 1024.0);
            double totalGb = totalB / (1024.0 * 1024.0 * 1024.0);
            double pctUsed = 100.0 * (1.0 - (double)freeB / totalB);
            KpiDisk.Text = $"{freeGb:F0} GB boş";
            TxtConnDiskState.Text = $"%{pctUsed:F0} DOLU";
            BadgeConnDisk.Background = pctUsed > 85
                ? new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C))
                : new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            TxtConnDiskTarget.Text = $"Servis: {nodeId} | {clipsDir} ({freeGb:F0}/{totalGb:F0} GB boş)";
        }
        else
        {
            TxtConnDiskState.Text = "AKTİF";
            BadgeConnDisk.Background = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            TxtConnDiskTarget.Text = $"Servis: {nodeId} | Clips: {clipsDir}";
        }

        // Sessions
        var sessResp = await _rpc.CallAsync("system.get_sessions");
        if (sessResp.Ok && sessResp.Result.TryGetProperty("sessions", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            long selectedId = (SessionsGrid.SelectedItem as SessionRow)?.Id ?? -1;
            _sessions.Clear();
            int externalCtrls = 0;
            var ipList = new List<string>();
            foreach (var s in arr.EnumerateArray())
            {
                var row = new SessionRow
                {
                    Id = GetLong(s, "id"),
                    ClientName = GetStr(s, "client_name", "TCP Client"),
                    RemoteIp = GetStr(s, "remote_ip", "-"),
                    RemotePort = (int)GetLong(s, "remote_port"),
                    ConnectedAt = GetStr(s, "connected_at", "-"),
                    LastMethod = GetStr(s, "last_method", "-"),
                    CommandCount = GetLong(s, "command_count"),
                    IsSelf = GetBool(s, "is_self"),
                    IsAudioStream = GetBool(s, "is_audio_stream")
                };
                _sessions.Add(row);
                if (!row.IsSelf && !row.IsAudioStream)
                {
                    externalCtrls++;
                    if (!ipList.Contains(row.RemoteIp)) ipList.Add(row.RemoteIp);
                }
            }
            if (selectedId > 0)
            {
                SessionsGrid.SelectedItem = _sessions.FirstOrDefault(x => x.Id == selectedId);
            }

            string bindAddr = GetStr(sessResp.Result, "bind_address", "0.0.0.0");
            long listenPort = GetLong(sessResp.Result, "port");
            TxtConnCtrlState.Text = $"{externalCtrls} CONTROLLER";
            BadgeConnCtrl.Background = externalCtrls > 0
                ? new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D))
                : new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
            TxtConnCtrlTarget.Text = externalCtrls > 0
                ? $"Port {bindAddr}:{listenPort} | Bağlı IP: {string.Join(", ", ipList)}"
                : $"Port {bindAddr}:{listenPort} | Şu anda harici Controller bağlı değil";
        }
    }

    private async Task LoadEngineConfigAsync()
    {
        var resp = await _rpc.CallAsync("system.get_engine_config");
        if (!resp.Ok)
        {
            SetFooter($"Engine yapılandırması okunamadı: {resp.Error}");
            return;
        }
        _configLoadedOnce = true;
        var c = resp.Result;
        TxtConfigPath.Text = $"Yapılandırma Dosyası: {GetStr(c, "active_config_path", "-")}";

        CfgNodeId.Text = GetStr(c, "node_id");
        SelectComboValue(CfgRole, GetStr(c, "role", "master"));
        CfgBindAddr.Text = GetStr(c, "ipc_bind_address", "0.0.0.0");
        CfgIpcPort.Text = GetLong(c, "ipc_port").ToString();

        CfgFailsafeClip.Text = GetStr(c, "failsafe_clip_path");
        SelectComboValue(CfgFailsafeMode, GetStr(c, "failsafe_mode", "black"));
        CfgAutoResume.IsChecked = GetBool(c, "auto_resume_state");
        CfgAutoSkip.IsChecked = GetBool(c, "auto_skip_on_fault");
        CfgBlackAlarm.Text = GetDbl(c, "black_alarm_sec").ToString("0.#");
        CfgBlackSkip.Text = GetDbl(c, "black_autoskip_sec").ToString("0.#");
        CfgFreezeAlarm.Text = GetDbl(c, "freeze_alarm_sec").ToString("0.#");
        CfgFreezeSkip.Text = GetDbl(c, "freeze_autoskip_sec").ToString("0.#");
        CfgSilenceAlarm.Text = GetDbl(c, "silence_alarm_sec").ToString("0.#");
        CfgDecodeStall.Text = GetLong(c, "decode_stall_autoskip_ms").ToString();

        CfgClipsDir.Text = GetStr(c, "clips_directory");
        CfgRecordingsDir.Text = GetStr(c, "recordings_directory");
        CfgLogoDir.Text = GetStr(c, "logo_directory");
        CfgBannerDir.Text = GetStr(c, "banner_directory");
        CfgStateFile.Text = GetStr(c, "state_file");
        CfgLogDir.Text = GetStr(c, "log_directory");

        SelectComboValue(CfgBackend, GetStr(c, "backend", "aja"));
        CfgDeviceIndex.Text = GetLong(c, "device_index").ToString();
        SelectComboValue(CfgRefSource, GetStr(c, "reference_source", "external"));
        CfgSdiOut.Text = GetLong(c, "sdi_output_channel").ToString();
        CfgSdiMirror.Text = GetLong(c, "sdi_output_mirror_channel").ToString();
        CfgSdiIn.Text = GetLong(c, "sdi_input_channel").ToString();
        CfgSharedLiveShm.Text = GetStr(c, "shared_live_input_shm");
        CfgSharedCard.IsChecked = GetBool(c, "shared_card_mode");
        CfgClockMaster.IsChecked = GetBool(c, "card_clock_master");

        SetFooter("Engine yapılandırması (engine.json) başarıyla okundu.");
    }

    private async Task SaveEngineConfigAsync()
    {
        if (!_rpc.IsConnected)
        {
            MessageBox.Show("Önce Engine'e bağlanın.", "Bağlantı Yok", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var payload = new
        {
            node_id = CfgNodeId.Text.Trim(),
            role = GetComboValue(CfgRole, "master"),
            ipc_bind_address = CfgBindAddr.Text.Trim(),
            ipc_port = ParseInt(CfgIpcPort.Text, 9550),
            failsafe_clip_path = CfgFailsafeClip.Text.Trim(),
            failsafe_mode = GetComboValue(CfgFailsafeMode, "black"),
            auto_resume_state = CfgAutoResume.IsChecked == true,
            auto_skip_on_fault = CfgAutoSkip.IsChecked == true,
            black_alarm_sec = ParseDbl(CfgBlackAlarm.Text, 10.0),
            black_autoskip_sec = ParseDbl(CfgBlackSkip.Text, 32.0),
            freeze_alarm_sec = ParseDbl(CfgFreezeAlarm.Text, 10.0),
            freeze_autoskip_sec = ParseDbl(CfgFreezeSkip.Text, 32.0),
            silence_alarm_sec = ParseDbl(CfgSilenceAlarm.Text, 10.0),
            decode_stall_autoskip_ms = ParseInt(CfgDecodeStall.Text, 6000),
            clips_directory = CfgClipsDir.Text.Trim(),
            recordings_directory = CfgRecordingsDir.Text.Trim(),
            logo_directory = CfgLogoDir.Text.Trim(),
            banner_directory = CfgBannerDir.Text.Trim(),
            state_file = CfgStateFile.Text.Trim(),
            log_directory = CfgLogDir.Text.Trim(),
            backend = GetComboValue(CfgBackend, "aja"),
            device_index = ParseInt(CfgDeviceIndex.Text, 0),
            reference_source = GetComboValue(CfgRefSource, "external"),
            sdi_output_channel = ParseInt(CfgSdiOut.Text, 1),
            sdi_output_mirror_channel = ParseInt(CfgSdiMirror.Text, 0),
            sdi_input_channel = ParseInt(CfgSdiIn.Text, 3),
            shared_live_input_shm = CfgSharedLiveShm.Text.Trim(),
            shared_card_mode = CfgSharedCard.IsChecked == true,
            card_clock_master = CfgClockMaster.IsChecked == true
        };

        var resp = await _rpc.CallAsync("system.save_engine_config", payload, timeoutMs: 6000);
        if (!resp.Ok)
        {
            MessageBox.Show($"Engine ayarları kaydedilemedi:\n{resp.Error}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        bool restartNeeded = GetBool(resp.Result, "restart_required");
        string msg = restartNeeded
            ? "Ayarlar engine.json dosyasına kalıcı olarak kaydedildi ve canlı parametreler uygulandı.\n\nNot: Port, IP veya AJA SDI donanım değişikliklerinin devreye girmesi için Engine servisini yeniden başlatmanız gerekir."
            : "Ayarlar engine.json dosyasına kalıcı olarak kaydedildi ve canlı olarak uygulandı (yeniden başlatma gerekmez).";
        SetFooter("Engine ayarları kaydedildi.");
        MessageBox.Show(msg, "Kaydedildi", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task TestInfrastructureConnectionsAsync()
    {
        TxtConnTransferTarget.Text = $"{_settings.TransferServiceHost}:{_settings.TransferServicePort}";
        TxtConnOrchTarget.Text = _settings.OrchestratorApiUrl;
        TxtConnNasTarget.Text = _settings.NasMamUnc;

        // 1. Transfer 202 TCP test
        bool trOk = await TestTcpAsync(_settings.TransferServiceHost, _settings.TransferServicePort, 1500);
        TxtConnTransferState.Text = trOk ? "ERİŞİLEBİLİR" : "ERİŞİLEMEDİ";
        BadgeConnTransfer.Background = new SolidColorBrush(trOk ? Color.FromRgb(0x15, 0x80, 0x3D) : Color.FromRgb(0xB9, 0x1C, 0x1C));

        // 2. Orchestrator HTTP (/health, /api/v1/health) + TCP port fallback
        bool orchOk = false;
        string orchLabel = "ERİŞİLEMEDİ";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            string baseUrl = _settings.OrchestratorApiUrl.TrimEnd('/');
            foreach (string ep in new[] { "/health", "/api/v1/health", "/api/health" })
            {
                try
                {
                    var res = await http.GetAsync(baseUrl + ep);
                    if (res.IsSuccessStatusCode)
                    {
                        orchOk = true;
                        orchLabel = "AKTİF (HTTP 200)";
                        break;
                    }
                }
                catch { }
            }
            if (!orchOk && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            {
                int port = uri.Port > 0 ? uri.Port : 80;
                if (await TestTcpAsync(uri.Host, port, 1500))
                {
                    orchOk = true;
                    orchLabel = "ERİŞİLEBİLİR (TCP)";
                }
            }
        }
        catch { }
        TxtConnOrchState.Text = orchLabel;
        BadgeConnOrch.Background = new SolidColorBrush(orchOk ? Color.FromRgb(0x15, 0x80, 0x3D) : Color.FromRgb(0xB9, 0x1C, 0x1C));

        // 3. NAS UNC test
        bool nasOk = await Task.Run(() =>
        {
            try { return Directory.Exists(_settings.NasMamUnc); }
            catch { return false; }
        });
        TxtConnNasState.Text = nasOk ? "ERİŞİLEBİLİR" : "ERİŞİLEMEDİ";
        BadgeConnNas.Background = new SolidColorBrush(nasOk ? Color.FromRgb(0x15, 0x80, 0x3D) : Color.FromRgb(0xB9, 0x1C, 0x1C));
    }

    private static async Task<bool> TestTcpAsync(string host, int port, int timeoutMs)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    private async Task RefreshLogsAsync()
    {
        if (!_rpc.IsConnected) return;
        var resp = await _rpc.CallAsync("system.get_logs", new { limit = 300 });
        if (!resp.Ok || !resp.Result.TryGetProperty("entries", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        _allLogs.Clear();
        foreach (var e in arr.EnumerateArray())
        {
            _allLogs.Add(new LogRow
            {
                Timestamp = GetStr(e, "timestamp"),
                Level = GetStr(e, "level"),
                Component = GetStr(e, "component"),
                Message = GetStr(e, "message")
            });
        }
        _allLogs.Reverse();
        ApplyLogFilter();
    }

    private void ApplyLogFilter()
    {
        if (LogsGrid == null || LogSearchBox == null || LogLevelFilter == null) return;
        string q = (LogSearchBox.Text ?? "").Trim();
        int mode = LogLevelFilter.SelectedIndex;
        _filteredLogs.Clear();
        foreach (var row in _allLogs)
        {
            if (mode == 1 && row.Level != "WARN" && row.Level != "ERROR" && row.Level != "FATAL") continue;
            if (mode == 2 && row.Level != "ERROR" && row.Level != "FATAL") continue;
            if (!string.IsNullOrEmpty(q) &&
                !row.Message.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !row.Component.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            _filteredLogs.Add(row);
        }
    }

    private void RefreshLocalServiceStatus()
    {
        try
        {
            using var sc = new ServiceController(CurrentServiceName);
            var st = sc.Status;
            WinServiceLabel.Text = $"Servis: {st}";
            BtnSvcStart.IsEnabled = st == ServiceControllerStatus.Stopped;
            BtnSvcStop.IsEnabled = st == ServiceControllerStatus.Running;
            BtnSvcRestart.IsEnabled = st == ServiceControllerStatus.Running;
        }
        catch
        {
            WinServiceLabel.Text = "Servis: Uzak Sunucu";
            BtnSvcStart.IsEnabled = false;
            BtnSvcStop.IsEnabled = false;
            BtnSvcRestart.IsEnabled = false;
        }
    }

    private void LoadProfileFieldsToUi()
    {
        ProfHdHost.Text = _settings.HdEngineHost;
        ProfHdPort.Text = _settings.HdEnginePort.ToString();
        ProfHdSvc.Text = _settings.HdServiceName;
        ProfWayHost.Text = _settings.WayEngineHost;
        ProfWayPort.Text = _settings.WayEnginePort.ToString();
        ProfWaySvc.Text = _settings.WayServiceName;
        ProfTransferHost.Text = _settings.TransferServiceHost;
        ProfOrchUrl.Text = _settings.OrchestratorApiUrl;
        ProfNasMam.Text = _settings.NasMamUnc;
        ProfNasSetup.Text = _settings.NasSetupUnc;
        ProfAllowedCtrl.Text = _settings.AllowedControllerNote;
        ProfOperatorName.Text = _settings.OperatorName;
        ProfSvcAccount.Text = _settings.WindowsServiceAccount;
        ProfNasUser.Text = _settings.NasUsername;
        ProfNasPass.Password = ManagerSettings.UnprotectSecret(_settings.NasPasswordProtected);
        ProfOrchKey.Password = ManagerSettings.UnprotectSecret(_settings.OrchestratorApiKeyProtected);
    }

    private void SaveManagerProfile()
    {
        _settings.HdEngineHost = ProfHdHost.Text.Trim();
        _settings.HdEnginePort = ParseInt(ProfHdPort.Text, 9550);
        _settings.HdServiceName = ProfHdSvc.Text.Trim();
        _settings.WayEngineHost = ProfWayHost.Text.Trim();
        _settings.WayEnginePort = ParseInt(ProfWayPort.Text, 9551);
        _settings.WayServiceName = ProfWaySvc.Text.Trim();
        _settings.TransferServiceHost = ProfTransferHost.Text.Trim();
        _settings.OrchestratorApiUrl = ProfOrchUrl.Text.Trim();
        _settings.NasMamUnc = ProfNasMam.Text.Trim();
        _settings.NasSetupUnc = ProfNasSetup.Text.Trim();
        _settings.AllowedControllerNote = ProfAllowedCtrl.Text.Trim();
        _settings.OperatorName = ProfOperatorName.Text.Trim();
        _settings.WindowsServiceAccount = ProfSvcAccount.Text.Trim();
        _settings.NasUsername = ProfNasUser.Text.Trim();
        _settings.NasPasswordProtected = ManagerSettings.ProtectSecret(ProfNasPass.Password);
        _settings.OrchestratorApiKeyProtected = ManagerSettings.ProtectSecret(ProfOrchKey.Password);
        _settings.Save();

        SetFooter($"Profil kaydedildi ({ManagerSettings.SettingsPath}).");
        _ = TestInfrastructureConnectionsAsync();
        MessageBox.Show("Bağlantı ve kullanıcı profili kaydedildi.", "Kaydedildi", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task DisconnectSelectedSessionAsync()
    {
        if (SessionsGrid.SelectedItem is not SessionRow row)
        {
            MessageBox.Show("Kesmek için tablodan bir oturum seçin.", "Seçim Gerekli", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (row.IsSelf)
        {
            MessageBox.Show("Kendi Engine Manager oturumunuzu kesemezsiniz.", "Uyarı", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var confirm = MessageBox.Show(
            $"#{row.Id} ({row.ClientName} — {row.RemoteIp}:{row.RemotePort}) bağlantısı kesilsin mi?",
            "Bağlantıyı Kes", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var resp = await _rpc.CallAsync("system.disconnect_client", new { client_id = row.Id });
        SetFooter(resp.Ok ? $"Oturum #{row.Id} ({row.RemoteIp}) bağlantısı kesildi." : $"Hata: {resp.Error}");
        await RefreshStatusAndSessionsAsync();
    }

    private void UpdateConnectionBadge(bool connected, string label)
    {
        StatusBadgeText.Text = label;
        StatusBadge.Background = new SolidColorBrush(connected
            ? Color.FromRgb(0x15, 0x80, 0x3D)
            : Color.FromRgb(0x99, 0x1B, 0x1B));
        StatusDot.Fill = new SolidColorBrush(connected
            ? Color.FromRgb(0x4A, 0xDE, 0x80)
            : Color.FromRgb(0xF8, 0x71, 0x71));
    }

    private void UpdateLockUi(bool locked)
    {
        LockBadge.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleLock.Content = locked ? "🔓 Komut Kilidi: AÇIK" : "🔒 Komut Kilidi: KAPALI";
        BtnToggleLock.Background = new SolidColorBrush(locked
            ? Color.FromRgb(0xB4, 0x53, 0x09)
            : Color.FromRgb(0x47, 0x55, 0x69));
    }

    private void SetFooter(string text) => FooterStatusText.Text = $"{DateTime.Now:HH:mm:ss} — {text}";

    // ===== UI EVENT HANDLERS =====

    private void BtnSelectHd_Click(object sender, RoutedEventArgs e) => SelectChannelProfile("hd", connectNow: true);
    private void BtnSelectWay_Click(object sender, RoutedEventArgs e) => SelectChannelProfile("way", connectNow: true);
    private void BtnSelectReji_Click(object sender, RoutedEventArgs e) => SelectChannelProfile("reji", connectNow: true);

    // ===== ISOLATED 3-CHANNEL CONTROL & ZERO-DOWNTIME SINGLE-CHANNEL UPDATER =====

    private void ScanUpdateVersions()
    {
        if (UpdateVersionCombo == null) return;
        string prev = UpdateVersionCombo.Text;
        UpdateVersionCombo.Items.Clear();
        try
        {
            string root = _settings.NasSetupUnc;
            if (Directory.Exists(root))
            {
                var dirs = Directory.GetDirectories(root, "BroadcastEngineService-*")
                    .Select(d => new DirectoryInfo(d))
                    .OrderByDescending(d => d.LastWriteTime)
                    .ToList();
                foreach (var d in dirs)
                {
                    string exe = Path.Combine(d.FullName, "BroadcastEngineService.exe");
                    if (File.Exists(exe))
                    {
                        UpdateVersionCombo.Items.Add(new ComboBoxItem
                        {
                            Content = $"{d.Name}  ({File.GetLastWriteTime(exe):dd.MM.yyyy HH:mm})",
                            Tag = exe
                        });
                    }
                }
            }
        }
        catch { }
        if (UpdateVersionCombo.Items.Count > 0)
            UpdateVersionCombo.SelectedIndex = 0;
    }

    private void RefreshAllChannelCards()
    {
        RefreshOneChannelCard(_settings.HdServiceName, "BroadcastEngineService_HD.exe", CardHdBadge, CardHdStatus, CardHdExeInfo);
        RefreshOneChannelCard(_settings.WayServiceName, "BroadcastEngineService_WAY.exe", CardWayBadge, CardWayStatus, CardWayExeInfo);
        RefreshOneChannelCard(_settings.RejiServiceName, "BroadcastEngineService_REJI.exe", CardRejiBadge, CardRejiStatus, CardRejiExeInfo);
    }

    private void RefreshOneChannelCard(string svcName, string defaultExeName, Border badge, TextBlock statusText, TextBlock exeInfo)
    {
        string exePath = ResolveServiceExePath(svcName, Path.Combine(_settings.EngineInstallDir, defaultExeName));
        string fileDesc = File.Exists(exePath)
            ? $"EXE: {Path.GetFileName(exePath)} | {File.GetLastWriteTime(exePath):dd.MM.yyyy HH:mm} ({new FileInfo(exePath).Length / (1024.0 * 1024.0):F2} MB)"
            : $"EXE: {Path.GetFileName(exePath)} (yerel diskte yok)";
        exeInfo.Text = fileDesc;

        try
        {
            using var sc = new ServiceController(svcName);
            var st = sc.Status;
            statusText.Text = st == ServiceControllerStatus.Running ? "ÇALIŞIYOR" : st.ToString().ToUpperInvariant();
            badge.Background = new SolidColorBrush(st == ServiceControllerStatus.Running
                ? Color.FromRgb(0x15, 0x80, 0x3D)
                : Color.FromRgb(0xB9, 0x1C, 0x1C));
        }
        catch
        {
            statusText.Text = "UZAK / KURULU DEĞİL";
            badge.Background = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
        }
    }

    private static string ResolveServiceExePath(string svcName, string fallbackPath)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svcName}");
            string raw = key?.GetValue("ImagePath")?.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(raw))
            {
                raw = raw.Trim();
                if (raw.StartsWith('"'))
                {
                    int end = raw.IndexOf('"', 1);
                    if (end > 1) return raw.Substring(1, end - 1);
                }
                int sp = raw.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (sp > 0) return raw.Substring(0, sp + 4).Trim('"');
            }
        }
        catch { }
        return fallbackPath;
    }

    private async Task UpdateSingleChannelAsync(string channelLabel, string svcName, string defaultExeName)
    {
        string? srcExe = (UpdateVersionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(srcExe) || !File.Exists(srcExe))
        {
            MessageBox.Show("Lütfen önce geçerli bir güncelleme sürümü seçin veya Gözat (.exe) ile dosya seçin.",
                "Kaynak EXE Gerekli", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string targetExe = ResolveServiceExePath(svcName, Path.Combine(_settings.EngineInstallDir, defaultExeName));
        if (string.Equals(Path.GetFileName(targetExe), "BroadcastEngineService.exe", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(
                $"'{svcName}' servisi hâlâ ortak 'BroadcastEngineService.exe' dosyasını kullanıyor.\n\nTekli güncelleme yapabilmek için önce 206 sunucusunda EXE ayrıştırma scriptini çalıştırın (_HD.exe / _WAY.exe / _REJI.exe).",
                "Ortak EXE Uyarısı", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            $"SADECE {channelLabel} ({svcName}) servisi durdurulup güncellenecek:\n\nKaynak: {srcExe}\nHedef:  {targetExe}\n\nDiğer kanallar KESİNLİKLE durdurulmayacak. Devam edilsin mi?",
            $"{channelLabel} Tekli Güncelleme", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            SetFooter($"{channelLabel} güncelleniyor (diğer kanallar yayında kalıyor)...");
            await Task.Run(() =>
            {
                using var sc = new ServiceController(svcName);
                if (sc.Status != ServiceControllerStatus.Stopped)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                Thread.Sleep(800);

                if (File.Exists(targetExe))
                {
                    string bak = $"{targetExe}.{DateTime.Now:yyyyMMdd_HHmm}.bak";
                    File.Copy(targetExe, bak, true);
                }
                File.Copy(srcExe, targetExe, true);

                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            });

            RefreshAllChannelCards();
            RefreshLocalServiceStatus();
            SetFooter($"{channelLabel} başarıyla güncellendi ve başlatıldı!");
            MessageBox.Show($"{channelLabel} başarıyla güncellendi ve çalışıyor (diğer kanallar kesintisiz devam etti).",
                "Güncelleme Tamamlandı", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            RefreshAllChannelCards();
            MessageBox.Show($"{channelLabel} güncelleme hatası (Yönetici yetkisi gerekebilir):\n{ex.Message}",
                "Güncelleme Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnScanVersions_Click(object sender, RoutedEventArgs e)
    {
        ScanUpdateVersions();
        SetFooter("70 NAS kurulum sürümleri tarandı.");
    }

    private void BtnBrowseExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Engine EXE (*.exe)|*.exe",
            Title = "Güncelleme için BroadcastEngineService.exe seçin"
        };
        if (dlg.ShowDialog() != true) return;
        var item = new ComboBoxItem { Content = $"Özel: {Path.GetFileName(dlg.FileName)} ({dlg.FileName})", Tag = dlg.FileName };
        UpdateVersionCombo.Items.Insert(0, item);
        UpdateVersionCombo.SelectedIndex = 0;
    }

    private void BtnRefreshChannels_Click(object sender, RoutedEventArgs e)
    {
        RefreshAllChannelCards();
        SetFooter("HD, WAY ve REJİ servis durumları yenilendi.");
    }

    private async void BtnCardHdStart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.HdServiceName, "start");
    private async void BtnCardHdStop_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.HdServiceName, "stop");
    private async void BtnCardHdRestart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.HdServiceName, "restart");
    private async void BtnCardHdUpdate_Click(object sender, RoutedEventArgs e) => await UpdateSingleChannelAsync("HD", _settings.HdServiceName, "BroadcastEngineService_HD.exe");

    private async void BtnCardWayStart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.WayServiceName, "start");
    private async void BtnCardWayStop_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.WayServiceName, "stop");
    private async void BtnCardWayRestart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.WayServiceName, "restart");
    private async void BtnCardWayUpdate_Click(object sender, RoutedEventArgs e) => await UpdateSingleChannelAsync("WAY", _settings.WayServiceName, "BroadcastEngineService_WAY.exe");

    private async void BtnCardRejiStart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.RejiServiceName, "start");
    private async void BtnCardRejiStop_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.RejiServiceName, "stop");
    private async void BtnCardRejiRestart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(_settings.RejiServiceName, "restart");
    private async void BtnCardRejiUpdate_Click(object sender, RoutedEventArgs e) => await UpdateSingleChannelAsync("REJİ", _settings.RejiServiceName, "BroadcastEngineService_REJI.exe");
    private async void BtnConnect_Click(object sender, RoutedEventArgs e) => await ConnectAndRefreshAsync();
    private async void BtnTestConnections_Click(object sender, RoutedEventArgs e)
    {
        SetFooter("Altyapı bağlantıları test ediliyor...");
        await TestInfrastructureConnectionsAsync();
        SetFooter("Altyapı bağlantı testi tamamlandı.");
    }

    private async void BtnRefreshSessions_Click(object sender, RoutedEventArgs e) => await RefreshStatusAndSessionsAsync();
    private async void BtnDisconnectSelected_Click(object sender, RoutedEventArgs e) => await DisconnectSelectedSessionAsync();

    private async void BtnDisconnectAll_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Bu Engine'e bağlı TÜM Controller ve izleme bağlantıları kesilecek (yayın devam eder).\nOnaylıyor musunuz?",
            "Tüm Controller Bağlantılarını Kes", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var resp = await _rpc.CallAsync("system.disconnect_client", new { disconnect_all_others = true });
        long cnt = resp.Ok ? GetLong(resp.Result, "disconnected_count") : 0;
        SetFooter(resp.Ok ? $"{cnt} harici oturum bağlantısı kesildi." : $"Hata: {resp.Error}");
        await RefreshStatusAndSessionsAsync();
    }

    private async void BtnToggleLock_Click(object sender, RoutedEventArgs e)
    {
        bool nextLock = !_controlLocked;
        var resp = await _rpc.CallAsync("system.set_control_lock", new { locked = nextLock });
        if (resp.Ok)
        {
            _controlLocked = nextLock;
            UpdateLockUi(_controlLocked);
            SetFooter(_controlLocked
                ? "Controller komut kilidi AÇILDI — Controller artık play/stop/liste değişikliği yapamaz."
                : "Controller komut kilidi KAPATILDI — Controller normal komut gönderebilir.");
        }
        else
        {
            SetFooter($"Kilit değiştirilemedi: {resp.Error}");
        }
    }

    private async void BtnLoadEngineConfig_Click(object sender, RoutedEventArgs e) => await LoadEngineConfigAsync();
    private async void BtnSaveEngineConfig_Click(object sender, RoutedEventArgs e) => await SaveEngineConfigAsync();

    private void BtnResetWatchdogDefaults_Click(object sender, RoutedEventArgs e)
    {
        SelectComboValue(CfgFailsafeMode, "black");
        CfgAutoResume.IsChecked = true;
        CfgAutoSkip.IsChecked = true;
        CfgBlackAlarm.Text = "10";
        CfgBlackSkip.Text = "32";
        CfgFreezeAlarm.Text = "10";
        CfgFreezeSkip.Text = "32";
        CfgSilenceAlarm.Text = "10";
        CfgDecodeStall.Text = "6000";
        SetFooter("Watchdog varsayılan değerleri form alanlarına yüklendi (uygulamak için Kaydet'e basın).");
    }

    private void BtnSaveManagerProfile_Click(object sender, RoutedEventArgs e) => SaveManagerProfile();

    private void BtnClearSecrets_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show("Kayıtlı NAS şifresi ve Orchestrator API anahtarı silinsin mi?",
            "Şifreleri Sil", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        ProfNasPass.Password = "";
        ProfOrchKey.Password = "";
        _settings.NasPasswordProtected = "";
        _settings.OrchestratorApiKeyProtected = "";
        _settings.Save();
        SetFooter("Kayıtlı şifreler temizlendi.");
    }

    private void BtnResetProfile_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show("Tüm yerel bağlantı profili varsayılan değerlere sıfırlansın mı?",
            "Profili Sıfırla", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        bool dark = _settings.IsDarkTheme;
        _settings = new ManagerSettings { IsDarkTheme = dark };
        _settings.Save();
        LoadProfileFieldsToUi();
        SetFooter("Bağlantı profili varsayılan değerlere sıfırlandı.");
    }

    private void BtnCopySummary_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== SEMERKAND-TV ENGINE KURULUM & BAĞLANTI ÖZETİ ===");
        sb.AppendLine($"HD Engine       : {_settings.HdEngineHost}:{_settings.HdEnginePort} ({_settings.HdServiceName})");
        sb.AppendLine($"WAY Engine      : {_settings.WayEngineHost}:{_settings.WayEnginePort} ({_settings.WayServiceName})");
        sb.AppendLine($"Transfer Servis : {_settings.TransferServiceHost}");
        sb.AppendLine($"Orchestrator DB : {_settings.OrchestratorApiUrl}");
        sb.AppendLine($"NAS MAM Arşiv   : {_settings.NasMamUnc}");
        sb.AppendLine($"NAS Kurulum     : {_settings.NasSetupUnc}");
        sb.AppendLine($"Servis Hesabı   : {_settings.WindowsServiceAccount}");
        sb.AppendLine($"Yetkili MCR     : {_settings.AllowedControllerNote}");
        Clipboard.SetText(sb.ToString());
        SetFooter("Kurulum özeti panoya kopyalandı.");
    }

    private async void BtnRefreshLogs_Click(object sender, RoutedEventArgs e) => await RefreshLogsAsync();
    private void LogFilter_Changed(object sender, EventArgs e) => ApplyLogFilter();

    private void BtnClearLogsView_Click(object sender, RoutedEventArgs e)
    {
        _allLogs.Clear();
        _filteredLogs.Clear();
        SetFooter("Log görünümü temizlendi (Yenile ile tekrar çekebilirsiniz).");
    }

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        var sel = LogsGrid.SelectedItems.Cast<LogRow>().ToList();
        if (sel.Count == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, sel.Select(x => $"{x.Timestamp} [{x.Level}] [{x.Component}] {x.Message}")));
        SetFooter($"{sel.Count} log satırı panoya kopyalandı.");
    }

    private void BtnExportLogs_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Metin Dosyası (*.txt)|*.txt",
            FileName = $"engine_{_activeChannel}_logs_{DateTime.Now:yyyyMMdd_HHmm}.txt"
        };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllLines(dlg.FileName,
            _filteredLogs.Select(x => $"{x.Timestamp} [{x.Level}] [{x.Component}] {x.Message}"),
            Encoding.UTF8);
        SetFooter($"Loglar kaydedildi: {dlg.FileName}");
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_settings.IsDarkTheme);
        _settings.Save();
    }

    private async void BtnSvcStart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(CurrentServiceName, "start");
    private async void BtnSvcStop_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(CurrentServiceName, "stop");
    private async void BtnSvcRestart_Click(object sender, RoutedEventArgs e) => await ControlNamedServiceAsync(CurrentServiceName, "restart");

    private async Task ControlNamedServiceAsync(string svcName, string action)
    {
        if (action is "stop" or "restart")
        {
            var confirm = MessageBox.Show(
                $"Yerel '{svcName}' servisi {(action == "stop" ? "DURDURULACAK" : "YENİDEN BAŞLATILACAK")}.\n(Diğer kanallar etkilenmez.)\nOnaylıyor musunuz?",
                "Servis İşlemi", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }
        try
        {
            SetFooter($"Servis işlemi ({action}): {svcName}...");
            await Task.Run(() =>
            {
                using var sc = new ServiceController(svcName);
                if (action == "start" && sc.Status == ServiceControllerStatus.Stopped)
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                }
                else if (action == "stop" && sc.Status == ServiceControllerStatus.Running)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                }
                else if (action == "restart")
                {
                    if (sc.Status == ServiceControllerStatus.Running)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    }
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                }
            });
            RefreshLocalServiceStatus();
            RefreshAllChannelCards();
            SetFooter($"Servis işlemi tamamlandı: {svcName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Servis işlemi başarısız (Yönetici olarak çalıştırmanız gerekebilir):\n{ex.Message}",
                "Servis Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ===== JSON & PARSE HELPERS =====

    private static string GetStr(JsonElement e, string key, string def = "") =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? def) : def;

    private static long GetLong(JsonElement e, string key, long def = 0) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.TryGetInt64(out long val)
            ? val : def;

    private static double GetDbl(JsonElement e, string key, double def = 0) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.TryGetDouble(out double val)
            ? val : def;

    private static bool GetBool(JsonElement e, string key, bool def = false) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : def;

    private static int ParseInt(string s, int def) => int.TryParse(s.Trim(), out int v) ? v : def;
    private static double ParseDbl(string s, double def) =>
        double.TryParse(s.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : def;

    private static void SelectComboValue(ComboBox cb, string val)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Content?.ToString(), val, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private static string GetComboValue(ComboBox cb, string def) =>
        (cb.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? def;
}
