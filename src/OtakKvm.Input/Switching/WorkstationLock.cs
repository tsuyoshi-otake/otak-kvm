using System.Runtime.InteropServices;

namespace OtakKvm.Input.Switching;

/// <summary>
/// Thin wrapper over <c>user32!LockWorkStation</c>. Called from the
/// Ctrl+Alt+L hotkey path — equivalent to the user pressing Win+L.
/// </summary>
public static partial class WorkstationLock
{
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();

    public static bool Lock() => LockWorkStation();
}
