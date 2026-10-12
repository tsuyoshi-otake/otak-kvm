using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>
/// IPC connect and a client's own close are written at Trace, below the
/// diagnostics log's Debug default (#16); a disconnect for any other reason
/// stays at Debug.
/// </summary>
public class IpcDiagnosticsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ClientConnectAndDisconnect_AreLoggedAtTraceWithTheRemainingClientCount()
    {
        var pipeName = $"otak-kvm-test-{Guid.NewGuid():N}";
        var log = new IpcLogCapture();
        await using var server = new NdjsonRpcServer(pipeName, log);
        server.Start();

        var first = await NdjsonRpcClient.ConnectAsync(pipeName, Patience);
        var closeFirst = new Lazy<Task>(() => first.DisposeAsync().AsTask());
        try
        {
            await WaitUntilAsync(() => log.WithId(KvmLogEvents.IpcClientConnected.Id).Count == 1);

            // Close the first client from inside the log call that announces
            // the second one and let its disconnect be logged before that call
            // returns. The count it reports is then what the server held when
            // it announced the second client, which must already include it.
            log.OnConnected = connected =>
            {
                if (connected == 2)
                {
                    closeFirst.Value.GetAwaiter().GetResult();
                    SpinWait.SpinUntil(
                        () => log.WithId(KvmLogEvents.IpcClientDisconnected.Id).Count == 1, Patience);
                }
            };
            await using var second = await NdjsonRpcClient.ConnectAsync(pipeName, Patience);
            await WaitUntilAsync(() => log.WithId(KvmLogEvents.IpcClientDisconnected.Id).Count == 1);

            var joined = log.WithId(KvmLogEvents.IpcClientConnected.Id);
            joined.Count.ShouldBe(2);
            joined.ShouldAllBe(e => e.Level == LogLevel.Trace);
            var left = log.WithId(KvmLogEvents.IpcClientDisconnected.Id).ShouldHaveSingleItem();
            left.Level.ShouldBe(LogLevel.Trace);
            left.Reason.ShouldBe("Closed");
            left.RemainingClients.ShouldBe(1);
            left.HasException.ShouldBeFalse();
        }
        finally
        {
            await closeFirst.Value;
        }
    }

    [Fact]
    public async Task ADisconnectForAnotherReason_StaysAtDebug()
    {
        var pipeName = $"otak-kvm-test-{Guid.NewGuid():N}";
        var log = new IpcLogCapture();
        await using var server = new NdjsonRpcServer(
            pipeName, log, new NdjsonRpcServerOptions { MaxLineChars = 64 });
        server.RegisterMethod("echo", (_, _) => Task.FromResult("ok"));
        server.Start();

        await using (var client = await NdjsonRpcClient.ConnectAsync(pipeName, Patience))
        {
            // The server answers a too-long line with an error and hangs up.
            await Should.ThrowAsync<Exception>(
                client.CallAsync<string>("echo", new string('x', 200), TestContext.Current.CancellationToken)
                    .WaitAsync(Patience, TestContext.Current.CancellationToken));
            await WaitUntilAsync(() => log.WithId(KvmLogEvents.IpcClientDisconnected.Id).Count == 1);
        }

        var left = log.WithId(KvmLogEvents.IpcClientDisconnected.Id).ShouldHaveSingleItem();
        left.Reason.ShouldBe("RequestTooLarge");
        left.Level.ShouldBe(LogLevel.Debug);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Patience);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    private sealed record IpcLogEntry(
        LogLevel Level, EventId EventId, string? Reason, int? RemainingClients, bool HasException);

    private sealed class IpcLogCapture : ILogger
    {
        private readonly List<IpcLogEntry> _entries = [];
        private readonly object _gate = new();

        /// <summary>Runs inside the logging call, outside the lock, with the connected-event count.</summary>
        public volatile Action<int>? OnConnected;

        public IReadOnlyList<IpcLogEntry> WithId(int id)
        {
            lock (_gate)
            {
                return [.. _entries.Where(e => e.EventId.Id == id)];
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string? reason = null;
            int? remaining = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                {
                    if (key == "Reason")
                    {
                        reason = value?.ToString();
                    }
                    else if (key == "RemainingClients" && value is int count)
                    {
                        remaining = count;
                    }
                }
            }

            int connected;
            lock (_gate)
            {
                _entries.Add(new IpcLogEntry(logLevel, eventId, reason, remaining, exception is not null));
                connected = _entries.Count(e => e.EventId.Id == KvmLogEvents.IpcClientConnected.Id);
            }

            if (eventId.Id == KvmLogEvents.IpcClientConnected.Id)
            {
                OnConnected?.Invoke(connected);
            }
        }
    }
}
