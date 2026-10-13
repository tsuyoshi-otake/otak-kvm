using System.IO.Pipes;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Tests;

/// <summary>
/// The App connects within <see cref="ServiceConnection.ConnectTimeout"/>
/// (2 s). A test server creates its pipe on a thread-pool thread, which the
/// first tests of a busy run (two CI cores, every test assembly at once) can
/// delay past that bound; the test then fails before it tests anything.
/// </summary>
internal static class TestPipe
{
    /// <summary>Return once the pipe accepts a connection (a probe that closes at once).</summary>
    public static void WaitUntilListening(string pipe)
    {
        using var probe = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
        probe.Connect(TimeSpan.FromSeconds(30));
    }
}
