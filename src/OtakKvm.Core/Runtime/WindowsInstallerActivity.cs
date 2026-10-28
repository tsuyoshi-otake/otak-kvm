namespace OtakKvm.Core.Runtime;

/// <summary>
/// Whether Windows Installer is executing an installation right now. It holds
/// <see cref="ExecuteMutexName"/> for the whole transaction, and until the
/// transaction ends the files it removed or replaced can still come back in a
/// rollback. Elsewhere than Windows the mutex never exists.
/// </summary>
public static class WindowsInstallerActivity
{
    /// <summary>Held by Windows Installer while it executes an installation.</summary>
    public const string ExecuteMutexName = @"Global\_MSIExecute";

    /// <summary>True while Windows Installer executes an installation.</summary>
    public static bool IsRunning() => NamedMutexExists(ExecuteMutexName);

    /// <summary>
    /// True when a mutex named <paramref name="name"/> exists, including one
    /// this process may not open (access denied still means it exists).
    /// </summary>
    public static bool NamedMutexExists(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var mutex))
            {
                return false;
            }

            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
