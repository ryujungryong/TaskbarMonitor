using System.Threading;

namespace TaskbarMonitor;

/// <summary>
/// Session-scoped single-instance guard.
///
/// The guard is a process-lifetime named mutex under the "Local\" namespace, so
/// every process in the current interactive session shares it - a normal and an
/// elevated copy of this app see the same name - while a second Windows session
/// (for example an RDP logon) keeps its own instance. Only the instance that
/// created the mutex owns it; a later instance just observes it and never
/// releases it.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    /// <summary>Shown by a duplicate launch; the exact wording is part of the contract.</summary>
    public const string DuplicateMessage = "이미 앱이 작동중입니다";

    /// <summary>Exit code of a launch that stopped because another instance is running.</summary>
    public const int DuplicateExitCode = 3;

    public const string MutexName = @"Local\TaskbarMonitor.SingleInstance.7E2C41B9";

    private Mutex? _mutex;

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    public static bool TryAcquire(out SingleInstance? instance) => TryAcquire(MutexName, out instance);

    public static bool TryAcquire(string name, out SingleInstance? instance)
    {
        Mutex mutex;
        bool createdNew;
        try
        {
            mutex = new Mutex(initiallyOwned: true, name, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // The name already exists but was created by a higher-privileged instance
            // whose ACL denies us. That still means "another instance is running": report
            // a duplicate instead of crashing. Never widen the ACL just to look inside.
            instance = null;
            return false;
        }

        if (!createdNew)
        {
            // Another instance owns the name. Drop our handle and never release theirs.
            mutex.Dispose();
            instance = null;
            return false;
        }

        instance = new SingleInstance(mutex);
        return true;
    }

    public void Dispose()
    {
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not the owning thread (for example a finalizer); closing the handle still frees it.
        }

        mutex.Dispose();
    }
}
