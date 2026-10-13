using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OtakKvm.Service.SessionAgent;
using static OtakKvm.Service.SessionAgent.SessionAgentNativeMethods;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The token the launcher starts the session agent with (#35) can do what
/// the launch does with it: take a session id and start a process. The tests
/// do not run as SYSTEM, so the token is a copy of the test process's own.
/// </summary>
public sealed class WtsSessionAgentHostTokenTests
{
    private const int ErrorPrivilegeNotHeld = 1314;

    [Fact]
    public void OpenAgentToken_KeepsOnlyTheAgentsPrivileges()
    {
        var token = WtsSessionAgentHost.OpenAgentToken();
        try
        {
            AgentToken.Unneeded(AgentToken.ReadPrivileges(token).Select(p => p.Name), AgentToken.KeptPrivileges)
                .ShouldBeEmpty();
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [Fact]
    public void OpenAgentToken_CanTakeASessionId()
    {
        var token = WtsSessionAgentHost.OpenAgentToken();
        try
        {
            var session = (uint)Process.GetCurrentProcess().SessionId;
            if (SetTokenInformation(token, TokenSessionId, ref session, sizeof(uint)))
            {
                return; // running as SYSTEM
            }

            // Outside SYSTEM only the missing SeTcbPrivilege may refuse it;
            // access denied (5) means the handle lacks the access to change it.
            Marshal.GetLastPInvokeError().ShouldBe(ErrorPrivilegeNotHeld);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [Fact]
    public void StartWithToken_RunsAProcessWithTheAgentToken()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var token = WtsSessionAgentHost.OpenAgentToken();
        SafeProcessHandle process;
        try
        {
            (process, _) = WtsSessionAgentHost.StartWithToken(token, cmd, "\"" + cmd + "\" /c exit 7", desktopName: null);
        }
        finally
        {
            CloseHandle(token);
        }

        using (process)
        using (var exited = new ProcessWait(process))
        {
            exited.WaitOne(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            GetExitCodeProcess(process.DangerousGetHandle(), out var code).ShouldBeTrue();
            code.ShouldBe(7u);
        }
    }

    private sealed class ProcessWait : WaitHandle
    {
        public ProcessWait(SafeProcessHandle process) =>
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }
}
