using System.IO;

namespace TaskbarMonitor;

/// <summary>
/// Breadcrumb for the failures the overlay has nowhere else to show: a sample that
/// threw, a tick that stalled, or hardware the shutdown could not close. A freeze
/// reported after the fact is only diagnosable if it was written down when it happened.
/// </summary>
internal static class Diagnostics
{
    private const long MaxBytes = 1 << 20;

    private static readonly object Gate = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMonitor",
        "monitor.log");

    public static void Log(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var file = new FileInfo(LogPath);
                if (file.Exists && file.Length > MaxBytes)
                {
                    file.Delete();
                }

                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must never be the reason monitoring stops.
        }
    }
}
