using System.Windows;

namespace BroadcastControlUI;

public partial class InsertLiveDialog : Window
{
    public string LiveTitle { get; private set; } = "CANLI YAYIN (SDI 3)";
    public int DurationMinutes { get; private set; } = 60;
    public string LogoFile { get; private set; } = "Semerkand_Tv_Logo_Corner_HD_Canli.mov";

    public InsertLiveDialog(bool isEnglish)
    {
        InitializeComponent();
        if (isEnglish)
        {
            Title = "Insert Live (SDI)";
            HeaderLabel.Text = "📡 Insert LIVE Item Below Selection";
            TitleLabel.Text = "Live Event Title:";
            LiveTitleBox.Text = "LIVE SDI IN";
            DurationLabel.Text = "Duration (Minutes — Default 60, 0 = Manual):";
            LogoLabel.Text = "Auto Logo:";
            CancelBtn.Content = "Cancel";
            OkBtn.Content = "✓ Insert";
        }
        Loaded += (_, _) =>
        {
            LiveTitleBox.Focus();
            LiveTitleBox.SelectAll();
        };
    }

    private void DurationPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string mins)
            LiveMinutesBox.Text = mins;
    }

    private void OkBtn_Click(object sender, RoutedEventArgs e)
    {
        LiveTitle = string.IsNullOrWhiteSpace(LiveTitleBox.Text) ? "LIVE SDI IN" : LiveTitleBox.Text.Trim();
        if (!int.TryParse(LiveMinutesBox.Text.Trim(), out int mins)) mins = 60;
        DurationMinutes = Math.Max(0, mins);
        LogoFile = LiveLogoCombo.Text?.Trim() ?? "";
        DialogResult = true;
    }
}
