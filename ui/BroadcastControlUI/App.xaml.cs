using System.Windows;
using BroadcastControlUI.Services;

namespace BroadcastControlUI;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i].Trim();
            if ((arg.Equals("--profile", StringComparison.OrdinalIgnoreCase) ||
                 arg.Equals("-p", StringComparison.OrdinalIgnoreCase)) && i + 1 < e.Args.Length)
            {
                ControllerSettings.ActiveProfile = e.Args[++i].Trim().ToLowerInvariant();
            }
            else if (arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                ControllerSettings.ActiveProfile = arg.Substring("--profile=".Length).Trim().ToLowerInvariant();
            }
            else if (arg.Equals("--way", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/way", StringComparison.OrdinalIgnoreCase))
            {
                ControllerSettings.ActiveProfile = "way";
            }
            else if (arg.Equals("--single", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("-s", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/single", StringComparison.OrdinalIgnoreCase))
            {
                ControllerSettings.SingleChannelMode = true;
            }
            else if (arg.Equals("--dual", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("-d", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/dual", StringComparison.OrdinalIgnoreCase))
            {
                ControllerSettings.SingleChannelMode = false;
            }
            else if (arg.Equals("--engine-settings", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/engine-settings", StringComparison.OrdinalIgnoreCase))
            {
                ControllerSettings.OpenEngineSettingsOnLaunch = true;
            }
        }
        base.OnStartup(e);
    }
}
