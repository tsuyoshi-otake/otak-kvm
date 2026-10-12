using System.Runtime.InteropServices;

namespace OtakKvm.App;

/// <summary>What the Service Control Manager reports for the installed Service.</summary>
internal enum ServiceRunState
{
    /// <summary>The state could not be read.</summary>
    Unknown,

    /// <summary>No service of that name is installed (a sideload or console run).</summary>
    NotInstalled,

    Stopped,
    StartPending,
    StopPending,
    Running,

    /// <summary>Paused, or pausing / continuing; otak-kvm does not support either.</summary>
    Paused,
}

/// <summary>
/// Reads the installed Service's state from the SCM, so the tray can say
/// "stopped" instead of "cannot connect" when the pipe does not answer (#15).
/// The default service DACL lets interactive users query the status.
/// </summary>
internal static class ServiceControlQuery
{
    /// <summary>The name the installer registers the Service under.</summary>
    public const string ServiceName = "otak-kvm";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ErrorServiceDoesNotExist = 1060;

    /// <summary>The Service's state; never throws.</summary>
    public static ServiceRunState Query(string serviceName = ServiceName)
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero)
        {
            return ServiceRunState.Unknown;
        }

        try
        {
            var service = OpenServiceW(manager, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist
                    ? ServiceRunState.NotInstalled
                    : ServiceRunState.Unknown;
            }

            try
            {
                return QueryServiceStatus(service, out var status)
                    ? FromScmState(status.CurrentState)
                    : ServiceRunState.Unknown;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    /// <summary>Maps <c>SERVICE_STATUS.dwCurrentState</c>.</summary>
    internal static ServiceRunState FromScmState(uint state) => state switch
    {
        1 => ServiceRunState.Stopped,
        2 => ServiceRunState.StartPending,
        3 => ServiceRunState.StopPending,
        4 => ServiceRunState.Running,
        5 or 6 or 7 => ServiceRunState.Paused,
        _ => ServiceRunState.Unknown,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
