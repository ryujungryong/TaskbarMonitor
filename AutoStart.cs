using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace TaskbarMonitor;

/// <summary>
/// Windows logon autostart through a per-user Task Scheduler task.
///
/// A Run-key entry starts the app at the logged-on user's own privilege, which is below
/// what the CPU temperature sensor needs; this app now requires elevation, so the Run key
/// could only ever start it behind a UAC prompt or not at all. The task instead runs for
/// the current user, at logon, with an interactive token at the highest available run
/// level, which is what an elevated launch without a stored password looks like.
///
/// Nothing is written unless the user saves the settings window, and the checkbox reads
/// the OS state rather than a cached JSON flag, so the two cannot drift apart.
/// </summary>
public static class AutoStart
{
    /// <summary>The scheduled task this app owns, in the root Task Scheduler folder.</summary>
    public const string TaskName = "TaskbarMonitor";

    /// <summary>Our own legacy per-user Run value; removed once the task carries the same choice.</summary>
    public const string LegacyValueName = "TaskbarMonitor";

    public const string LegacyRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>The apphost that started this process; never the dotnet host.</summary>
    public static string ExecutablePath() =>
        ExecutablePath(Environment.ProcessPath, AppContext.BaseDirectory);

    /// <summary>
    /// Resolves the path to register. Started as `dotnet TaskbarMonitor.dll` the apphost
    /// beside the assembly is the deployed executable; it is returned even when missing so
    /// the registration refuses it, rather than the dotnet host being registered and
    /// silently starting nothing.
    /// </summary>
    internal static string ExecutablePath(string? processPath, string baseDirectory) =>
        IsAppHost(processPath)
            ? processPath!
            : Path.Combine(baseDirectory, "TaskbarMonitor.exe");

    public static bool IsRegistered(out string? error) => IsRegistered(TaskName, out error);

    /// <summary>
    /// True when the task is registered, enabled, and its command still exists on disk
    /// (or when our legacy Run value is present and awaits migration on next save).
    /// </summary>
    internal static bool IsRegistered(string taskName, out string? error)
    {
        error = null;
        var legacy = taskName == TaskName && LegacyRunValuePresent(out error);
        return IsTaskHealthy(taskName) || legacy;
    }

    /// <summary>True when a task with this name exists in the root folder.</summary>
    internal static bool TaskExists(string taskName) =>
        Run(SchtasksPath, $"/Query /TN \"{taskName}\"", out _) == 0;

    internal static bool IsTaskHealthy(string taskName)
    {
        var xml = QueryXml(taskName, out _);
        if (string.IsNullOrEmpty(xml))
        {
            return false;
        }

        try
        {
            var doc = XDocument.Parse(xml);
            var enabled = doc.Descendants(Ns + "Settings").Elements(Ns + "Enabled").FirstOrDefault()?.Value;
            if (string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var cmd = doc.Descendants(Ns + "Exec").Elements(Ns + "Command").FirstOrDefault()?.Value;
            return IsRunnableAppHost(cmd);
        }
        catch
        {
            return false;
        }
    }

    public static bool Apply(bool enabled, out string? error)
    {
        if (!Apply(TaskName, ExecutablePath(), enabled, out error))
        {
            return false;
        }

        // The Run value can no longer start this elevated build; drop our own entry only
        // after the task carries the same choice, so the user's setting is never lost.
        return RemoveLegacyRunValue(out error);
    }

    /// <summary>
    /// Registers or removes the logon task. Idempotent: registering overwrites, removing
    /// succeeds when there is nothing to remove. Registering refuses anything but a real
    /// apphost that exists, so the task can never be left pointing at the dotnet host or
    /// at a file that is not there.
    /// </summary>
    internal static bool Apply(string taskName, string executablePath, bool enabled, out string? error)
    {
        error = null;
        if (enabled && !IsRunnableAppHost(executablePath))
        {
            error = $"등록할 실행 파일이 없어 자동 실행을 켜지 않았습니다: {executablePath}";
            return false;
        }

        if (!enabled)
        {
            // A missing task is already "off"; only a real failure is reported.
            var exit = Run(SchtasksPath, $"/Delete /TN \"{taskName}\" /F", out var deleteMessage);
            if (exit != 0 && TaskExists(taskName))
            {
                error = $"자동 실행 작업을 삭제하지 못했습니다: {deleteMessage}";
                return false;
            }

            return true;
        }

        return RegisterTask(taskName, BuildXml(executablePath, CurrentUserId()), CurrentUserId(), out error);
    }

    /// <summary>
    /// Registers the task through the Task Scheduler COM service, handing the definition over
    /// in-process.
    ///
    /// schtasks can only take a definition from a file, and it opens that file with a
    /// read-only share - so any handle we hold with write access makes the call fail, which is
    /// exactly why a locked temp file cannot be used here. Handing the XML straight to the
    /// service removes the artefact instead of guarding it: there is nothing on disk for a
    /// same-user process to swap between our write and the elevated read, and no ACL is
    /// touched either way.
    /// </summary>
    private static bool RegisterTask(string taskName, string xml, string userId, out string? error)
    {
        error = null;
        object? serviceObject = null;
        object? folderObject = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                error = "작업 스케줄러 서비스를 찾지 못했습니다.";
                return false;
            }

            dynamic service = Activator.CreateInstance(type)!;
            serviceObject = (object)service;
            service.Connect();

            dynamic folder = service.GetFolder(@"\");
            folderObject = (object)folder;

            // The principal is passed exactly as the definition declares it, so it does not
            // matter whether the service takes it from the call or from the XML.
            const int CreateOrUpdate = 6;
            const int InteractiveToken = 3;
            folder.RegisterTask(taskName, xml, CreateOrUpdate, userId, null, InteractiveToken, null);
            return true;
        }
        catch (Exception ex)
        {
            error = $"자동 실행 작업을 등록하지 못했습니다 ({ex.GetType().Name}): {ex.Message}";
            return false;
        }
        finally
        {
            if (folderObject is not null)
            {
                Marshal.FinalReleaseComObject(folderObject);
            }

            if (serviceObject is not null)
            {
                Marshal.FinalReleaseComObject(serviceObject);
            }
        }
    }

    /// <summary>
    /// The task definition as Task Scheduler stores it, or null with a reason when the task
    /// cannot be read. Used to verify a registration actually carries the intended command,
    /// run level, logon type and trigger.
    /// </summary>
    internal static string? QueryXml(string taskName, out string? error)
    {
        error = null;
        var exit = Run(SchtasksPath, $"/Query /TN \"{taskName}\" /XML", out var output);
        if (exit == 0 && output.Length > 0)
        {
            return output;
        }

        error = $"작업 정의를 읽지 못했습니다: {output}";
        return null;
    }

    /// <summary>
    /// Logon task definition. Every value the app depends on is set explicitly: the command
    /// is the deployed apphost, the principal is the current user with an interactive token
    /// at HighestAvailable, and the execution time limit is unlimited - Task Scheduler's
    /// 72 hour default would otherwise kill a monitor that is meant to stay up.
    /// </summary>
    internal static string BuildXml(string executablePath, string userId) =>
        new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(Ns + "Task",
                new XAttribute("version", "1.2"),
                new XElement(Ns + "RegistrationInfo",
                    new XElement(Ns + "Description", "TaskbarMonitor 오버레이를 로그온 시 관리자 권한으로 시작합니다."),
                    new XElement(Ns + "Author", userId)),
                new XElement(Ns + "Triggers",
                    new XElement(Ns + "LogonTrigger",
                        new XElement(Ns + "Enabled", "true"),
                        new XElement(Ns + "UserId", userId))),
                new XElement(Ns + "Principals",
                    new XElement(Ns + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(Ns + "UserId", userId),
                        new XElement(Ns + "LogonType", "InteractiveToken"),
                        new XElement(Ns + "RunLevel", "HighestAvailable"))),
                new XElement(Ns + "Settings",
                    new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(Ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(Ns + "AllowHardTerminate", "true"),
                    new XElement(Ns + "StartWhenAvailable", "true"),
                    new XElement(Ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(Ns + "IdleSettings",
                        new XElement(Ns + "StopOnIdleEnd", "false"),
                        new XElement(Ns + "RestartOnIdle", "false")),
                    new XElement(Ns + "AllowStartOnDemand", "true"),
                    new XElement(Ns + "Enabled", "true"),
                    new XElement(Ns + "Hidden", "false"),
                    new XElement(Ns + "RunOnlyIfIdle", "false"),
                    new XElement(Ns + "WakeToRun", "false"),
                    new XElement(Ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(Ns + "Priority", "7"),
                    new XElement(Ns + "RestartOnFailure",
                        new XElement(Ns + "Interval", "PT1M"),
                        new XElement(Ns + "Count", "3"))),
                new XElement(Ns + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(Ns + "Exec",
                        new XElement(Ns + "Command", executablePath),
                        new XElement(Ns + "WorkingDirectory", Path.GetDirectoryName(executablePath) ?? string.Empty)))))
        .ToString();

    /// <summary>DOMAIN\user of the account the task runs as.</summary>
    internal static string CurrentUserId() =>
        $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static bool LegacyRunValuePresent(out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath);
            return key?.GetValue(LegacyValueName) is string { Length: > 0 };
        }
        catch (Exception ex) when (IsRegistryFailure(ex))
        {
            error = $"레거시 자동 실행 값을 읽지 못했습니다 ({ex.GetType().Name}): {ex.Message}";
            return false;
        }
    }

    private static bool RemoveLegacyRunValue(out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath, writable: true);
            key?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (IsRegistryFailure(ex))
        {
            error = $"레거시 자동 실행 값을 지우지 못했습니다 ({ex.GetType().Name}): {ex.Message}";
            return false;
        }
    }

    private static string SchtasksPath =>
        Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    /// <summary>Upper bound for one schtasks call; it runs on the UI thread while the window waits.</summary>
    private static readonly TimeSpan SchtasksTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Exit code of a schtasks call; combined output is returned for reporting.</summary>
    private static int Run(string fileName, string arguments, out string output)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });

            if (process is null)
            {
                output = "schtasks.exe를 시작하지 못했습니다.";
                return -1;
            }

            // Both pipes are drained concurrently: reading one to the end first would block
            // while schtasks fills the other, and a stalled call would leave the definition
            // file locked for the rest of the session.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            // Without the timeout a wedged call freezes the settings window for good.
            if (!process.WaitForExit(SchtasksTimeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                output = $"schtasks.exe가 {SchtasksTimeout.TotalSeconds:0}초 안에 응답하지 않아 중단했습니다.";
                return -1;
            }

            var text = new StringBuilder(stdout.GetAwaiter().GetResult());
            text.Append(stderr.GetAwaiter().GetResult());
            output = text.ToString().Trim();
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            output = $"schtasks.exe 실행 실패 ({ex.GetType().Name}): {ex.Message}";
            return -1;
        }
    }

    /// <summary>A path the task can actually start: an apphost, not the host, and present.</summary>
    private static bool IsRunnableAppHost(string? path) => IsAppHost(path) && File.Exists(path);

    private static bool IsAppHost(string? path) =>
        !string.IsNullOrEmpty(path)
        && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
        && !Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    private static bool IsRegistryFailure(Exception ex) =>
        ex is UnauthorizedAccessException or System.Security.SecurityException or IOException;
}
