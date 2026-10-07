using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>IPC connect and disconnect are written to the diagnostics log at Debug.</summary>
public class IpcDiagnosticsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ClientConnectAndDisconnect_AreLoggedAtDebugWithTheRemainingClientCount()
    {
        var pipeName = $"otak-kvm-test-{Guid.NewGuid():N}";
        var log = new IpcLogCapture();
        await using var server = new NdjsonRpcServer(pipeName, log);
        server.Start();

        var first = await NdjsonRpcClient.ConnectAsync(pipeName, Patience);
        await using var second = await NdjsonRpcClient.ConnectAsync(pipeName, Patience);
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.IpcClientConnected.Id).Count == 2);

        await first.DisposeAsync();
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.IpcClientDisconnected.Id).Count == 1);

        log.WithId(KvmLogEvents.IpcClientConnected.Id).ShouldAllBe(e => e.Level == LogLevel.Debug);
        var left = log.WithId(KvmLogEvents.IpcClientDisconnected.Id).ShouldHaveSingleItem();
        left.Level.ShouldBe(LogLevel.Debug);
        left.Reason.ShouldBe("Closed");
        left.RemainingClients.ShouldBe(1);
        left.HasException.ShouldBeFalse();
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

            lock (_gate)
            {
                _entries.Add(new IpcLogEntry(logLevel, eventId, reason, remaining, exception is not null));
            }
        }
    }
}
