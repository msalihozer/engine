using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BroadcastRejiUI.Services;

namespace BroadcastRejiUI;

public partial class EngineConfigDialog : Window
{
    private readonly RejiRpcClient _rpc;

    public EngineConfigDialog(RejiRpcClient rpc)
    {
        InitializeComponent();
        _rpc = rpc;
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var resp = await _rpc.CallAsync("system.get_engine_config");
        if (!resp.Ok)
        {
            MessageBox.Show($"Engine ayarları okunamadı:\n{resp.Error}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
            return;
        }
        var c = resp.Result;
        CfgFilePathText.Text = $"Yapılandırma: {GetStr(c, "active_config_path", "-")}";
        ClipsDirBox.Text = GetStr(c, "clips_directory", @"D:\Clips4");
        LogDirBox.Text = GetStr(c, "log_directory", @"D:\BroadcastLogs\REJI");
        NodeIdBox.Text = GetStr(c, "node_id", "playout-206-reji");
        BindAddrBox.Text = GetStr(c, "ipc_bind_address", "0.0.0.0");
        PortBox.Text = GetLong(c, "ipc_port", 9552).ToString();
        DevIdxBox.Text = GetLong(c, "device_index", 0).ToString();
        SdiOutBox.Text = GetLong(c, "sdi_output_channel", 4).ToString();
        SharedCardCheck.IsChecked = GetBool(c, "shared_card_mode", true);
        ClockMasterCheck.IsChecked = GetBool(c, "card_clock_master", false);

        string refSrc = GetStr(c, "reference_source", "external");
        RefCombo.SelectedIndex = refSrc.Equals("freerun", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private async void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var payload = new
        {
            node_id = NodeIdBox.Text.Trim(),
            clips_directory = ClipsDirBox.Text.Trim(),
            log_directory = LogDirBox.Text.Trim(),
            ipc_bind_address = BindAddrBox.Text.Trim(),
            ipc_port = int.TryParse(PortBox.Text.Trim(), out int p) ? p : 9552,
            device_index = int.TryParse(DevIdxBox.Text.Trim(), out int d) ? d : 0,
            sdi_output_channel = int.TryParse(SdiOutBox.Text.Trim(), out int sdi) ? sdi : 4,
            reference_source = (RefCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "external",
            shared_card_mode = SharedCardCheck.IsChecked == true,
            card_clock_master = ClockMasterCheck.IsChecked == true
        };
        var resp = await _rpc.CallAsync("system.save_engine_config", payload, timeoutMs: 6000);
        if (!resp.Ok)
        {
            MessageBox.Show($"Kaydedilemedi:\n{resp.Error}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        bool restart = GetBool(resp.Result, "restart_required", false);
        MessageBox.Show(
            restart
                ? "Ayarlar kaydedildi. SDI/Port değişikliklerinin devreye girmesi için Reji Engine servisini yeniden başlatın."
                : "Ayarlar kaydedildi ve canlı olarak uygulandı.",
            "Kaydedildi", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private static string GetStr(JsonElement e, string k, string def = "") =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? def) : def;
    private static long GetLong(JsonElement e, string k, long def = 0) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.TryGetInt64(out long val) ? val : def;
    private static bool GetBool(JsonElement e, string k, bool def = false) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;
}
