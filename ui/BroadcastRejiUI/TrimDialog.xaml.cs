using System.Windows;

namespace BroadcastRejiUI;

public partial class TrimDialog : Window
{
    private readonly long _totalFrames;
    private bool _syncing;

    public long ResultInFrame { get; private set; }
    public long ResultOutFrame { get; private set; }

    public TrimDialog(string title, long totalFrames, long currentIn, long currentOut)
    {
        InitializeComponent();
        _totalFrames = Math.Max(25, totalFrames);
        ClipTitleText.Text = title;
        TotalInfoText.Text = $"Toplam Süre: {FramesToTc(_totalFrames)} ({_totalFrames} kare @ 25fps)";

        long initIn = Math.Clamp(currentIn, 0, _totalFrames - 1);
        long initOut = (currentOut > initIn && currentOut <= _totalFrames) ? currentOut : _totalFrames;

        _syncing = true;
        InSlider.Maximum = _totalFrames;
        OutSlider.Maximum = _totalFrames;
        InSlider.Value = initIn;
        OutSlider.Value = initOut;
        InTcBox.Text = FramesToTc(initIn);
        OutTcBox.Text = FramesToTc(initOut);
        _syncing = false;
        UpdateEffLabel();
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing) return;
        _syncing = true;
        long i = (long)InSlider.Value;
        long o = (long)OutSlider.Value;
        if (o <= i) o = Math.Min(_totalFrames, i + 25);
        InSlider.Value = i;
        OutSlider.Value = o;
        InTcBox.Text = FramesToTc(i);
        OutTcBox.Text = FramesToTc(o);
        _syncing = false;
        UpdateEffLabel();
    }

    private void UpdateEffLabel()
    {
        long i = ParseTc(InTcBox.Text, (long)InSlider.Value);
        long o = ParseTc(OutTcBox.Text, (long)OutSlider.Value);
        long dur = Math.Max(0, o - i);
        EffDurText.Text = $"Etkin Süre: {FramesToTc(dur)}  ({dur} kare)";
    }

    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        _syncing = true;
        InSlider.Value = 0;
        OutSlider.Value = _totalFrames;
        InTcBox.Text = FramesToTc(0);
        OutTcBox.Text = FramesToTc(_totalFrames);
        _syncing = false;
        UpdateEffLabel();
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        long i = Math.Max(0, ParseTc(InTcBox.Text, (long)InSlider.Value));
        long o = ParseTc(OutTcBox.Text, (long)OutSlider.Value);
        if (o <= i)
        {
            MessageBox.Show("Çıkış (OUT) noktası Giriş (IN) noktasından büyük olmalıdır.", "Geçersiz Trim", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ResultInFrame = i;
        ResultOutFrame = o;
        DialogResult = true;
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    public static string FramesToTc(long frames)
    {
        if (frames < 0) frames = 0;
        long f = frames % 25;
        long totalSec = frames / 25;
        long s = totalSec % 60;
        long m = (totalSec / 60) % 60;
        long h = totalSec / 3600;
        return $"{h:D2}:{m:D2}:{s:D2}:{f:D2}";
    }

    public static long ParseTc(string text, long fallback)
    {
        var parts = (text ?? "").Trim().Split(':', '.', ';');
        if (parts.Length == 4 &&
            long.TryParse(parts[0], out long h) &&
            long.TryParse(parts[1], out long m) &&
            long.TryParse(parts[2], out long s) &&
            long.TryParse(parts[3], out long f))
        {
            return ((h * 3600) + (m * 60) + s) * 25 + Math.Clamp(f, 0, 24);
        }
        if (parts.Length == 3 &&
            long.TryParse(parts[0], out long h3) &&
            long.TryParse(parts[1], out long m3) &&
            long.TryParse(parts[2], out long s3))
        {
            return ((h3 * 3600) + (m3 * 60) + s3) * 25;
        }
        return fallback;
    }
}
