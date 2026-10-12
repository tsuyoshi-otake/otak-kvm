using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using static OtakKvm.Service.SessionAgent.SessionAgentNativeMethods;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// Starts the session agent the way Mouse Without Borders starts its user
/// process: the Service duplicates its own LocalSystem token, sets the
/// token's session id to the console session and calls
/// <c>CreateProcessAsUser</c> on <c>winsta0\default</c>. The agent therefore
/// runs as SYSTEM (input injection is not blocked by UIPI, the firewall rule
/// for this executable still applies) but inside the user's session, where
/// low-level hooks and <c>SendInput</c> work.
/// </summary>
/// <remarks>
/// Requires the caller to be LocalSystem (SeTcbPrivilege for the session id,
/// SeAssignPrimaryTokenPrivilege for the process); any failure surfaces as a
/// <see cref="Win32Exception"/> from <see cref="Launch"/>.
/// </remarks>
public sealed class WtsSessionAgentHost : ISessionAgentHost
{
    private const string Desktop = @"winsta0\default";
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private int _sequence;

    public uint? ActiveConsoleSessionId()
    {
        var id = WTSGetActiveConsoleSessionId();
        return id == NoConsoleSession ? null : id;
    }

    public IAgentProcess Launch(uint sessionId)
    {
        var exe = Environment.ProcessPath
            ?? throw new InvalidOperationException("The Service executable path is unknown.");
        var stopEventName = $@"Global\otak-kvm-agent-stop-{Environment.ProcessId}-{Interlocked.Increment(ref _sequence)}";
        var stopEvent = CreateStopEvent(stopEventName);
        try
        {
            var arguments = new AgentCommandLine(stopEventName, Environment.ProcessId).ToArguments();
            var commandLine = "\"" + exe + "\" " + string.Join(' ', arguments);
            var (process, pid) = CreateInSession(sessionId, exe, commandLine);
            return new NativeAgentProcess(process, pid, stopEvent);
        }
        catch
        {
            stopEvent.Dispose();
            throw;
        }
    }

    // Only SYSTEM may signal it: a user process must not be able to stop the agent.
    private static EventWaitHandle CreateStopEvent(string name)
    {
        var security = new EventWaitHandleSecurity();
        security.SetOwner(LocalSystem);
        security.AddAccessRule(new EventWaitHandleAccessRule(LocalSystem, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        var handle = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out var createdNew, security);
        if (!createdNew)
        {
            handle.Dispose();
            throw new InvalidOperationException($"Stop event {name} already exists.");
        }

        return handle;
    }

    private static (SafeProcessHandle Process, int Pid) CreateInSession(uint sessionId, string exe, string commandLine)
    {
        var self = IntPtr.Zero;
        var token = IntPtr.Zero;
        var environment = IntPtr.Zero;
        var desktop = IntPtr.Zero;
        var commandLineBuffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
                    out self))
            {
                throw Failure("OpenProcessToken");
            }

            if (!DuplicateTokenEx(self, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out token))
            {
                throw Failure("DuplicateTokenEx");
            }

            var session = sessionId;
            if (!SetTokenInformation(token, TokenSessionId, ref session, sizeof(uint)))
            {
                throw Failure("SetTokenInformation(TokenSessionId)");
            }

            if (!CreateEnvironmentBlock(out environment, token, inherit: false))
            {
                throw Failure("CreateEnvironmentBlock");
            }

            desktop = Marshal.StringToHGlobalUni(Desktop);
            commandLineBuffer = Marshal.StringToHGlobalUni(commandLine); // must be writable
            var startup = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = desktop,
            };

            if (!CreateProcessAsUser(
                    token,
                    exe,
                    commandLineBuffer,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles: false,
                    CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                    environment,
                    Path.GetDirectoryName(exe),
                    ref startup,
                    out var info))
            {
                throw Failure("CreateProcessAsUser");
            }

            CloseHandle(info.hThread);
            return (new SafeProcessHandle(info.hProcess, ownsHandle: true), info.dwProcessId);
        }
        finally
        {
            if (commandLineBuffer != IntPtr.Zero) Marshal.FreeHGlobal(commandLineBuffer);
            if (desktop != IntPtr.Zero) Marshal.FreeHGlobal(desktop);
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            if (token != IntPtr.Zero) CloseHandle(token);
            if (self != IntPtr.Zero) CloseHandle(self);
        }
    }

    private static Win32Exception Failure(string call)
    {
        var error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{call} failed ({error}).");
    }

    private sealed class NativeAgentProcess : IAgentProcess
    {
        private readonly SafeProcessHandle _process;
        private readonly EventWaitHandle _stopEvent;
        private readonly ProcessWaitHandle _wait;
        private readonly RegisteredWaitHandle _registration;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public NativeAgentProcess(SafeProcessHandle process, int pid, EventWaitHandle stopEvent)
        {
            _process = process;
            _stopEvent = stopEvent;
            ProcessId = pid;
            _wait = new ProcessWaitHandle(process);
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _wait, (_, _) => _exited.TrySetResult(ReadExitCode()), null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public int ProcessId { get; }

        public Task<int> Exited => _exited.Task;

        public void RequestStop() => _stopEvent.Set();

        public void Kill()
        {
            if (!TerminateProcess(_process.DangerousGetHandle(), 1) && !_exited.Task.IsCompleted)
            {
                throw Failure("TerminateProcess");
            }
        }

        private int ReadExitCode() =>
            GetExitCodeProcess(_process.DangerousGetHandle(), out var code) ? unchecked((int)code) : -1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _registration.Unregister(null);
            _wait.Dispose();
            _process.Dispose();
            _stopEvent.Dispose();
        }
    }

    // Lets the thread pool wait on the process handle without owning it.
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process) =>
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }
}
