using System.Windows;

namespace TaskbarMonitor;

public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless verification modes: no window, no message loop, and they must
        // stay runnable while the overlay is already up.
        if (Flags.Has(e.Args, "--self-check") || Flags.Has(e.Args, "--diagnose"))
        {
            Shutdown(SelfCheck.Run(e.Args));
            return;
        }

        // A second launch reports the duplicate and leaves the running overlay alone.
        if (!SingleInstance.TryAcquire(out _singleInstance))
        {
            MessageBox.Show(
                SingleInstance.DuplicateMessage,
                "TaskbarMonitor",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(SingleInstance.DuplicateExitCode);
            return;
        }

        var settings = AppSettings.Load(AppSettings.FilePath, out var error);

        // Before any window: the right-click menu resolves its brushes when it is built,
        // and the palette must already match the Windows app theme at that moment.
        SystemTheme.Initialize();

        var window = new MainWindow(settings);
        window.Show();

        // Built after the window exists, and kept for the whole session: the overlay can be
        // hidden by the shell with no other way back to the app.
        _tray = new TrayIcon(window.ShowOverlay, window.OpenSettings, Shutdown);

        if (error is not null)
        {
            window.ReportSettingsError(error);
        }

        // Verification hook: open the settings window without a mouse gesture.
        if (Flags.Has(e.Args, "--settings"))
        {
            window.Dispatcher.BeginInvoke(window.OpenSettings);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Leaving the icon behind would strand a dead tray slot until the pointer hovers it.
        _tray?.Dispose();
        // Only the instance that created the mutex releases it.
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}

internal static class Flags
{
    public static bool Has(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    public static string? ValueOf(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
