using System.Windows;
using Forms = System.Windows.Forms;

namespace TaskbarMonitor;

/// <summary>
/// Notification-area icon, created on the WPF UI thread so the dispatcher pumps the
/// hidden window WinForms gives it. The overlay can legitimately be invisible - hidden
/// while the taskbar is slid away, or buried by the shell - so the icon is the way back
/// to the settings window and to an explicit re-show.
///
/// Windows Forms is already referenced for the color picker; this adds no new dependency.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;

    public TrayIcon(Action show, Action settings, Action exit)
    {
        var showItem = new Forms.ToolStripMenuItem("표시");
        showItem.Click += (_, _) => show();

        var settingsItem = new Forms.ToolStripMenuItem("설정");
        settingsItem.Click += (_, _) => settings();

        var exitItem = new Forms.ToolStripMenuItem("종료");
        exitItem.Click += (_, _) => exit();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(showItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        // The tray drop-down is WinForms, so it does not pick up the WPF menu palette on its
        // own: on a dark desktop it would open as a light menu next to a dark overlay menu.
        SystemTheme.ApplyTo(menu);

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "TaskbarMonitor",
            ContextMenuStrip = menu,
            Visible = true,
        };

        _icon.DoubleClick += (_, _) => show();
    }

    /// <summary>
    /// The same .ico the windows use. It is embedded as a WPF resource, so a missing or
    /// unreadable file throws here rather than leaving a silent blank tray slot.
    /// </summary>
    private static System.Drawing.Icon LoadIcon()
    {
        var resource = Application.GetResourceStream(
            new Uri("Assets/TaskbarMonitor.ico", UriKind.Relative));
        using var stream = resource.Stream;
        return new System.Drawing.Icon(stream);
    }

    /// <summary>
    /// Surfaces a settings or monitoring failure. The overlay window is hidden by design, so
    /// its tooltip never shows; the tray balloon is the only channel the user can see.
    /// </summary>
    public void ShowError(string message)
    {
        // A late failure can arrive while the icon is already torn down at shutdown.
        if (_icon.Visible)
        {
            _icon.ShowBalloonTip(5000, "TaskbarMonitor", message, Forms.ToolTipIcon.Warning);
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
