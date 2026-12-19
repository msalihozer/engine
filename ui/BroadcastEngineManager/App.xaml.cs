using System.Windows;

namespace BroadcastEngineManager;

public partial class App : Application
{
    public static string InitialChannel { get; private set; } = "hd";
    public static string? OverrideHost { get; private set; }
    public static int? OverridePort { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        for (int i = 0; i < e.Args.Length; i++)
        {
            string a = e.Args[i].Trim().ToLowerInvariant();
            if (a == "--way" || a == "-way")
            {
                InitialChannel = "way";
            }
            else if (a == "--hd" || a == "-hd")
            {
                InitialChannel = "hd";
            }
            else if (a == "--host" && i + 1 < e.Args.Length)
            {
                OverrideHost = e.Args[++i].Trim();
            }
            else if (a == "--port" && i + 1 < e.Args.Length && int.TryParse(e.Args[++i], out int p))
            {
                OverridePort = p;
            }
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }
}
