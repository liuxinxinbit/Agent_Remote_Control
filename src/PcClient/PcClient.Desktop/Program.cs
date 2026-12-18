using Avalonia;
using PcClient.Core.Runtime;

namespace PcClient.Desktop;

public sealed record DesktopLaunchOptions(
    string? StateDirectory,
    bool DisableBackgroundLoop,
    bool StartInTray = false);

internal static class Program
{
    internal static DesktopLaunchOptions LaunchOptions { get; private set; } = new(null, false);

    internal static DesktopSingleInstanceGuard? SingleInstanceGuard { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchOptions = ParseArgs(args);

        string resolvedStateDir = PcClientRuntime.ResolveStateDirectory(LaunchOptions.StateDirectory);
        using DesktopSingleInstanceGuard singleInstance = DesktopSingleInstanceGuard.TryAcquire(
            resolvedStateDir, activateExisting: !LaunchOptions.StartInTray);
        if (!singleInstance.IsPrimaryInstance)
        {
            return;
        }

        SingleInstanceGuard = singleInstance;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            SingleInstanceGuard = null;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static DesktopLaunchOptions ParseArgs(string[] args)
    {
        string? stateDir = null;
        bool noBackground = false;
        bool tray = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--no-background", StringComparison.OrdinalIgnoreCase))
            {
                noBackground = true;
            }
            else if (string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase))
            {
                tray = true;
            }
            else if (string.Equals(arg, "--state-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                stateDir = args[++i];
            }
        }

        return new DesktopLaunchOptions(stateDir, noBackground, tray && OperatingSystem.IsWindows() && !noBackground);
    }
}
