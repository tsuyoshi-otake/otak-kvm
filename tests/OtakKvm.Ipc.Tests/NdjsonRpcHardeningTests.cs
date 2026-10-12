using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>
/// Failure behaviour of the pipe server and client: one bad or slow
/// participant must not take down the connection, the others, or the
/// process (see the remarks of <see cref="NdjsonRpcServer"/>).
/// </summary>
public sealed class NdjsonRpcHardeningTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private static string UniquePipeName() => $"otak-kvm-test-{Guid.NewGuid():N}";

    /// <summary>
    /// A bare server end for tests that talk to the client directly. It uses
    /// the Service's own security so the owner is named explicitly: without
    /// it, an elevated administrator (the CI runner) creates pipes owned by
    /// BUILTIN\Administrators, which the client refuses.
    /// </summary>
    private static NamedPipeServerStream RawServerPipe(string pipeName) =>
        NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            PipeAccess.CreateServerSecurity());

    [Fact]
    public async Task MalformedRequestLine_GetsParseError_AndTheConnectionStaysUsable()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();
        await using var raw = await RawClient.ConnectAsync(pipeName);

        await raw.WriteLineAsync("{not json");
        var error = await raw.ReadJsonAsync();
        await raw.WriteLineAsync("""{"jsonrpc":"2.0","id":7,"method":"ping"}""");
        var reply = await raw.ReadJsonAsync();

        error.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(RpcErrorCode.ParseError);
        reply.GetProperty("id").GetInt32().ShouldBe(7);
        reply.GetProperty("result").GetString().ShouldBe("pong");
    }

    [Fact]
    public async Task OversizedRequestLine_IsRefused_AndTheConnectionCloses()
    {
        var pipeName = UniquePipeName();
        var called = false;
        await using var server = new NdjsonRpcServer(pipeName, options: new NdjsonRpcServerOptions { MaxLineChars = 256 });
        server.RegisterMethod<string>("ping", (_, _) =>
        {
            called = true;
            return Task.FromResult("pong");
        });
        server.Start();
        await using var raw = await RawClient.ConnectAsync(pipeName);

        await raw.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":\"" + new string('x', 1024) + "\"}");
        var error = await raw.ReadJsonAsync();
        var after = await raw.ReadLineAsync();

        error.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(RpcErrorCode.InvalidRequest);
        after.ShouldBeNull();   // end of stream: the server closed the connection
        called.ShouldBeFalse();
    }

    [Fact]
    public async Task ClientTheAuthorizerRefuses_IsDisconnectedBeforeAnyRequestRuns()
    {
        var pipeName = UniquePipeName();
        var called = false;
        await using var server = new NdjsonRpcServer(pipeName, options: new NdjsonRpcServerOptions
        {
            AuthorizeClient = (NamedPipeServerStream _, out uint session) =>
            {
                session = 99;
                return false;
            },
        });
        server.RegisterMethod<string>("ping", (_, _) =>
        {
            called = true;
            return Task.FromResult("pong");
        });
        server.Start();
        await using var raw = await RawClient.ConnectAsync(pipeName);

        try
        {
            await raw.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        }
        catch (IOException)
        {
            // The server may already have closed the pipe.
        }

        (await raw.ReadLineAsync()).ShouldBeNull();
        called.ShouldBeFalse();
        server.HasClients.ShouldBeFalse();
    }

    [Fact]
    public async Task ClientFromAnotherSession_IsServedOnlyWhenItIsTheTrustedProcess()
    {
        // The client is this test process. Naming a server session it is not
        // in makes it a client from another session, as the launcher in
        // session 0 is for the session agent.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var ownSession = (uint)self.SessionId;
        var otherSession = ownSession + 1;

        (await PingsAsync(PipeAccess.AllowSessionOrProcess(Environment.ProcessId, otherSession))).ShouldBeTrue();
        (await PingsAsync(PipeAccess.AllowSessionOrProcess(Environment.ProcessId + 1, otherSession))).ShouldBeFalse();
        (await PingsAsync(PipeAccess.AllowSessionOrProcess(null, otherSession))).ShouldBeFalse();
        (await PingsAsync(PipeAccess.AllowSessionOrProcess(null, ownSession))).ShouldBeTrue();
    }

    private static async Task<bool> PingsAsync(PipeClientAuthorizer authorize)
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName, options: new NdjsonRpcServerOptions
        {
            AuthorizeClient = authorize,
        });
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();
        await using var raw = await RawClient.ConnectAsync(pipeName);

        try
        {
            await raw.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        }
        catch (IOException)
        {
            return false;   // the server already closed the pipe
        }

        var line = await raw.ReadLineAsync();
        return line is not null
            && JsonDocument.Parse(line).RootElement.GetProperty("result").GetString() == "pong";
    }

    [Fact]
    public async Task ClientThatStopsReading_IsDropped_AndOthersStillGetEveryPush()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName, options: new NdjsonRpcServerOptions
        {
            // The production default. A tighter budget made the healthy
            // client miss pushes too when parallel test runs loaded the CPU.
            NotifyTimeout = TimeSpan.FromSeconds(2),
        });
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();

        // The stalled client is registered (it got a reply), then never reads again.
        await using var stalled = await RawClient.ConnectAsync(pipeName);
        await stalled.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await stalled.ReadJsonAsync();

        await using var healthy = await NdjsonRpcClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(5));
        var received = 0;
        healthy.NotificationReceived += (_, e) =>
        {
            if (e.Method == "big")
            {
                Interlocked.Increment(ref received);
            }
        };
        await healthy.CallAsync<string>("ping");

        // Large enough that the stalled client's pipe fills up within a few pushes.
        var payload = new { blob = new string('y', 256 * 1024) };
        const int pushes = 20;
        for (var i = 0; i < pushes; i++)
        {
            await server.NotifyAsync("big", payload).WaitAsync(Deadline);
        }

        await WaitUntilAsync(() => Volatile.Read(ref received) == pushes);
        (await healthy.CallAsync<string>("ping")).ShouldBe("pong");
    }

    [Fact]
    public async Task ClientDispose_AfterTheServerWentAway_DoesNotThrow()
    {
        var pipeName = UniquePipeName();
        var serverPipe = RawServerPipe(pipeName);
        var accept = serverPipe.WaitForConnectionAsync();
        var client = await NdjsonRpcClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(5));
        await accept.WaitAsync(Deadline);

        await serverPipe.DisposeAsync();
        await Should.ThrowAsync<IOException>(() => client.CallAsync<string>("ping").WaitAsync(Deadline));

        // Disposal must not throw on the broken pipe: an exception here
        // replaces whatever failure the caller was handling.
        await client.DisposeAsync();
    }

    [Fact]
    public async Task Client_SkipsAMalformedLine_AndKeepsReading()
    {
        var pipeName = UniquePipeName();
        await using var serverPipe = RawServerPipe(pipeName);
        var accept = serverPipe.WaitForConnectionAsync();
        await using var client = await NdjsonRpcClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(5));
        await accept.WaitAsync(Deadline);
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationReceived += (_, e) => seen.TrySetResult(e.Method);

        var bytes = Encoding.UTF8.GetBytes("this is not json\n[1,2]\n{\"jsonrpc\":\"2.0\",\"method\":\"after\"}\n");
        await serverPipe.WriteAsync(bytes);
        await serverPipe.FlushAsync();

        (await seen.Task.WaitAsync(Deadline)).ShouldBe("after");
        client.MalformedLines.ShouldBe(2);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("condition not met within " + Deadline);
            }

            await Task.Delay(20);
        }
    }

    /// <summary>A pipe client that speaks raw lines, for sending what the real client never would.</summary>
    private sealed class RawClient : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        private RawClient(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        }

        public static async Task<RawClient> ConnectAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000);
            return new RawClient(pipe);
        }

        public Task WriteLineAsync(string line) => _writer.WriteLineAsync(line).WaitAsync(Deadline);

        public async Task<string?> ReadLineAsync()
        {
            try
            {
                return await _reader.ReadLineAsync().WaitAsync(Deadline);
            }
            catch (IOException)
            {
                return null;   // broken pipe: the server closed it
            }
        }

        public async Task<JsonElement> ReadJsonAsync()
        {
            var line = await ReadLineAsync();
            line.ShouldNotBeNull();
            return JsonDocument.Parse(line).RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _writer.DisposeAsync();
            }
            catch (IOException)
            {
                // The server already closed the pipe.
            }

            _reader.Dispose();
            await _pipe.DisposeAsync();
        }
    }
}
