using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using PcClient.Core.Runtime;

namespace PcClient.Desktop;

public partial class App : Application
{
    private static readonly Uri TrayIconUri = new("avares://PcClient.Desktop/Assets/Tray.png");

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DesktopLaunchOptions options = Program.LaunchOptions;
            desktop.ShutdownMode = options.DisableBackgroundLoop
                ? ShutdownMode.OnMainWindowClose
                : ShutdownMode.OnExplicitShutdown;
            var runtime = new PcClientRuntime(options.StateDirectory);
            var startupCts = new CancellationTokenSource();
            var window = new MainWindow(runtime, options, () => desktop.Shutdown());
            TrayIcon? trayIcon = !options.DisableBackgroundLoop && OperatingSystem.IsWindows()
                ? CreateWindowsTrayIcon(window, () => desktop.Shutdown())
                : null;
            if (options.StartInTray && runtime.IsPaired && trayIcon is not null)
            {
                // Avalonia shows MainWindow on startup. Assign it only on the first user-initiated open.
                window.Opened += (_, _) => desktop.MainWindow ??= window;
            }
            else
            {
                desktop.MainWindow = window;
            }

            Program.SingleInstanceGuard?.SetActivationHandler(() =>
                Dispatcher.UIThread.Post(() => RestoreWindow(window)));

            Task startupTask = RunStartupSequenceAsync(runtime, options, startupCts.Token);
            desktop.Exit += (_, _) =>
            {
                startupCts.Cancel();
                try
                {
                    startupTask.GetAwaiter().GetResult();
                }
                finally
                {
                    startupCts.Dispose();
                    trayIcon?.Dispose();
                    runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private TrayIcon CreateWindowsTrayIcon(MainWindow window, Action exit)
    {
        var openItem = new NativeMenuItem("打开");
        openItem.Click += (_, _) => RestoreWindow(window);
        var exitItem = new NativeMenuItem("退出");
        exitItem.Click += (_, _) => exit();
        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(exitItem);

        using Stream icon = AssetLoader.Open(TrayIconUri);
        var trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(icon),
            ToolTipText = "Agent Remote Control · PC 客户端",
            Menu = menu,
            IsVisible = true
        };
        trayIcon.Clicked += (_, _) => RestoreWindow(window);
        TrayIcon.SetIcons(this, new TrayIcons { trayIcon });
        return trayIcon;
    }

    private static void RestoreWindow(MainWindow window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            // Some X11 window managers require the minimized window to be mapped again.
            if (OperatingSystem.IsLinux())
            {
                window.Hide();
            }
            window.WindowState = WindowState.Normal;
        }

        if (!window.IsVisible)
        {
            window.Show();
        }
        window.Activate();
    }

    private static async Task RunStartupSequenceAsync(
        PcClientRuntime runtime,
        DesktopLaunchOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            await runtime.DiscoverToolsAsync(
                createDefaultWorkspacesIfEmpty: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (!cancellationToken.IsCancellationRequested &&
            !options.DisableBackgroundLoop &&
            runtime.IsPaired)
        {
            runtime.StartBackgroundLoop();
        }
    }
}
