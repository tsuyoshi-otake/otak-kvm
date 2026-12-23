using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The 15100 receiver refuses connections the subnet policy rejects and
/// headers over the size limit, cuts connections that stall, and keeps
/// accepting after every one of them (#32).
/// </summary>
public sealed class LegacyClipboardChannelServerTests
{
    // Test value only; not a real security code.
    private const string Code = "clipboard-limit-code-0123";

    private static readonly LegacyPeerLite ServerContext = new(new MachineId(0x0C0C0C0C), "receiver", Code);
    private static readonly LegacyPeerLite SenderContext = new(new MachineId(0x5E5E5E5E), "sender", Code);

    private readonly ListLogger _log = new();

    [Fact]
    public async Task ConnectionOutsideTheSubnetPolicy_IsRefused_AndNothingIsReceived()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = RunningClipboardServer.Start(ServerContext, _log, validator: _ => false);

        await Should.ThrowAsync<Exception>(() => SendFileAsync(server.EndPoint, "a.txt", 16, cts.Token));

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("SubnetPolicy");
        entry.Level.ShouldBe(LogLevel.Warning);
        server.Received.Reader.TryRead(out _).ShouldBeFalse();
        _log.WithId(6005).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(LegacyClipboardHeader.MaxDataSize + 1)]
    [InlineData(-1)]
    public async Task HeaderOutsideTheSizeLimit_IsRefusedBeforeThePayload(long announced)
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = RunningClipboardServer.Start(ServerContext, _log);

        await using (var sender = await RawSender.ConnectAsync(server.EndPoint, cts.Token))
        {
            await sender.WriteAsync(new LegacyClipboardHeader(announced, "file:big.bin").ToBytes(), cts.Token);
            await sender.ReadUntilClosedAsync(cts.Token);
        }

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("TooLarge");
        entry.Level.ShouldBe(LogLevel.Warning);
        server.Received.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task MalformedHeader_IsRefused()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = RunningClipboardServer.Start(ServerContext, _log);

        var junk = new byte[LegacyClipboardHeader.WireSize];
        System.Text.Encoding.Unicode.GetBytes("no-separator").CopyTo(junk, 0);
        await using (var sender = await RawSender.ConnectAsync(server.EndPoint, cts.Token))
        {
            await sender.WriteAsync(junk, cts.Token);
            await sender.ReadUntilClosedAsync(cts.Token);
        }

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("Malformed");
        entry.Level.ShouldBe(LogLevel.Information);
    }

    [Fact]
    public async Task WrongSharedKey_IsRefusedAsUnknownScheme()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = RunningClipboardServer.Start(ServerContext, _log);

        var wrong = SenderContext with { SecurityCode = "other-test-code-98765" };
        await Should.ThrowAsync<Exception>(() => new LegacyClipboardChannelClient(wrong).SendAsync(
            server.EndPoint, LegacyClipboardHeader.ForFile(4, "a.txt"), new byte[4], push: true, ct: cts.Token));

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("UnknownScheme");
        entry.Level.ShouldBe(LogLevel.Information);
    }

    [Fact]
    public async Task SilentConnection_IsCutAtTheSetupDeadline_AndTheNextTransferIsReceived()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        var setup = TimeSpan.FromMilliseconds(500);
        // One slot: the next sender can only be accepted once the silent
        // connection has been cut.
        var limits = LegacyClipboardLimits.Default with { SetupTimeout = setup, MaxConcurrentTransfers = 1 };
        await using var server = RunningClipboardServer.Start(ServerContext, _log, limits: limits);

        using var silent = new TcpClient();
        await silent.ConnectAsync(server.EndPoint, cts.Token);
        var stopwatch = Stopwatch.StartNew();
        await SendFileAsync(server.EndPoint, "next.bin", 1000, cts.Token);
        var transfer = await server.NextAsync(cts.Token);
        stopwatch.Stop();

        transfer.Payload.Length.ShouldBe(1000);
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(setup - TimeSpan.FromMilliseconds(100));
        var entry = _log.WithId(6004).ShouldHaveSingleItem();
        entry.Prop<string>("Reason").ShouldBe("SetupTimeout");
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<long>("ElapsedMs").ShouldBeGreaterThanOrEqualTo((long)setup.TotalMilliseconds - 100);
    }

    [Fact]
    public async Task ConnectionThatStopsAfterTheHandshake_IsCutAtTheSetupDeadline()
    {
        // Scheme detection has a timeout of its own; this sender gets past
        // it and through the handshake, then never sends the header.
        using var cts = Timeout(TimeSpan.FromSeconds(10));
        var setup = TimeSpan.FromMilliseconds(500);
        var limits = LegacyClipboardLimits.Default with { SetupTimeout = setup };
        await using var server = RunningClipboardServer.Start(ServerContext, _log, limits: limits);

        await using (var sender = await RawSender.ConnectAsync(server.EndPoint, cts.Token))
        {
            await sender.ReadUntilClosedAsync(cts.Token);
        }

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("SetupTimeout");
        entry.Prop<long>("ElapsedMs").ShouldBeGreaterThanOrEqualTo((long)setup.TotalMilliseconds - 100);
        server.Received.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task PayloadThatStops_IsCutAfterTheIdleTimeout()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        var idle = TimeSpan.FromMilliseconds(400);
        var limits = LegacyClipboardLimits.Default with { ReadIdleTimeout = idle };
        await using var server = RunningClipboardServer.Start(ServerContext, _log, limits: limits);

        await using (var sender = await RawSender.ConnectAsync(server.EndPoint, cts.Token))
        {
            await sender.WriteAsync(LegacyClipboardHeader.ForFile(1000, "stalled.bin").ToBytes(), cts.Token);
            await sender.WriteAsync(new byte[32], cts.Token);
            await sender.ReadUntilClosedAsync(cts.Token);
        }

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("IdleTimeout");
        entry.Prop<long>("ElapsedMs").ShouldBeGreaterThanOrEqualTo((long)idle.TotalMilliseconds - 100);
        server.Received.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task PayloadThatTrickles_IsCutAtTheTransferDeadline()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        // Bytes every 100 ms keep the idle timer from firing; only the
        // deadline for the whole transfer ends it. The idle timer is the one
        // armed only while more than 2 s of the transfer is left (its first
        // second), and only a 2 s gap between reads trips it. 400 ms tripped
        // once right after a build, and 1 s once on the 2-core CI runner
        // while the other test hosts ran their CPU-heavy tests (#46).
        var whole = TimeSpan.FromSeconds(3);
        var limits = LegacyClipboardLimits.Default with
        {
            ReadIdleTimeout = TimeSpan.FromSeconds(2),
            TransferTimeout = whole,
        };
        await using var server = RunningClipboardServer.Start(ServerContext, _log, limits: limits);

        await using (var sender = await RawSender.ConnectAsync(server.EndPoint, cts.Token))
        {
            await sender.WriteAsync(LegacyClipboardHeader.ForFile(100_000, "slow.bin").ToBytes(), cts.Token);
            for (var i = 0; i < 100 && _log.WithId(6004).Count == 0; i++)
            {
                try
                {
                    await sender.WriteAsync(new byte[16], cts.Token);
                }
                catch (IOException)
                {
                    break;
                }

                await Task.Delay(100, cts.Token);
            }
        }

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("TransferTimeout");
        entry.Prop<long>("ElapsedMs").ShouldBeGreaterThanOrEqualTo((long)whole.TotalMilliseconds - 100);
    }

    [Fact]
    public async Task PayloadThatStopsWithLessLeftThanTheIdleTimeout_IsCutAtTheTransferDeadline()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        // Less of the transfer is left than the idle timeout, so the timer is
        // set for the transfer deadline rather than 6 s after the last byte.
        var whole = TimeSpan.FromSeconds(2);
        var limits = LegacyClipboardLimits.Default with
        {
            ReadIdleTimeout = TimeSpan.FromSeconds(6),
            TransferTimeout = whole,
        };
        await using var server = RunningClipboardServer.Start(ServerContext, _log, limits: limits);

        await using (var sender = await RawSender.ConnectAsync(server.EndPoint, cts.Token))
        {
            await sender.WriteAsync(LegacyClipboardHeader.ForFile(1000, "stalled.bin").ToBytes(), cts.Token);
            await sender.WriteAsync(new byte[32], cts.Token);
            await sender.ReadUntilClosedAsync(cts.Token);
        }

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("TransferTimeout");
        entry.Prop<long>("ElapsedMs").ShouldBeInRange(
            (long)whole.TotalMilliseconds - 100, (long)whole.TotalMilliseconds + 2000);
    }

    [Fact]
    public async Task HandlerThatThrows_DoesNotStopTheListener()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        // Transfers are handled concurrently, so the failing one is chosen by
        // name rather than by order.
        await using var server = RunningClipboardServer.Start(
            ServerContext,
            _log,
            onTransfer: t => t.Header.FileName == "first.bin"
                ? throw new InvalidOperationException("handler failure")
                : Task.CompletedTask);

        await SendFileAsync(server.EndPoint, "first.bin", 10, cts.Token);
        await SendFileAsync(server.EndPoint, "second.bin", 20, cts.Token);
        var transfer = await server.NextAsync(cts.Token);
        while (!_log.Entries.Any(e => e.Exception is InvalidOperationException))
        {
            await Task.Delay(20, cts.Token);
        }

        transfer.Header.FileName.ShouldBe("second.bin");
        server.Received.Reader.TryRead(out _).ShouldBeFalse();
        _log.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task ReceivedTransfer_IsLoggedByKindAndSize_NeverByName()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = RunningClipboardServer.Start(ServerContext, _log);

        await SendFileAsync(server.EndPoint, "secret-plan.docx", 123, cts.Token);
        await server.NextAsync(cts.Token);

        var entry = _log.WithId(6005).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<LegacyClipboardKind>("Kind").ShouldBe(LegacyClipboardKind.File);
        entry.Prop<int>("Bytes").ShouldBe(123);
        entry.Prop<MachineId>("PeerId").ShouldBe(SenderContext.SelfId);
        _log.Entries.ShouldAllBe(e => !e.Message.Contains("secret-plan", StringComparison.Ordinal));
    }

    private static Task SendFileAsync(IPEndPoint endpoint, string name, int bytes, CancellationToken ct) =>
        new LegacyClipboardChannelClient(SenderContext).SendAsync(
            endpoint, LegacyClipboardHeader.ForFile(bytes, name), new byte[bytes], push: true, ct: ct);

    // The rejection is logged after the socket closes, so the sender can see
    // the close first.
    private async Task<ListLogger.Entry> SingleRejectionAsync(CancellationToken ct)
    {
        while (_log.WithId(6004).Count == 0)
        {
            await Task.Delay(20, ct);
        }

        await Task.Delay(100, ct);
        return _log.WithId(6004).ShouldHaveSingleItem();
    }

    private static CancellationTokenSource Timeout(TimeSpan after)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(after);
        return cts;
    }

    /// <summary>A sender that gets through the handshake and then writes whatever the test wants.</summary>
    private sealed class RawSender : IAsyncDisposable
    {
        private readonly TcpClient _tcp;
        private readonly MwbSecureStreams _streams;

        private RawSender(TcpClient tcp, MwbSecureStreams streams)
        {
            _tcp = tcp;
            _streams = streams;
        }

        public static async Task<RawSender> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(endpoint, ct);
            var streams = await MwbSecureStreams.OpenAsync(
                tcp.GetStream(), Code, MwbCompat.Garage, LegacyClipboardHandshake.Channel, ct);
            var outgoing = LegacyClipboardHandshake.Build(SenderContext.SelfId, SenderContext.SelfName, push: true);
            await LegacyClipboardHandshake.ExchangeAsync(streams.EncryptStream, streams.DecryptStream, outgoing, ct);
            return new RawSender(tcp, streams);
        }

        // Whole cipher blocks reach the socket at once; only a partial last
        // block waits for disposal.
        public async Task WriteAsync(byte[] plaintext, CancellationToken ct)
        {
            await _streams.EncryptStream.WriteAsync(plaintext, ct);
            await _streams.EncryptStream.FlushAsync(ct);
        }

        // Keeps reading, so the close seen is the server's and never an RST
        // caused by unread bytes on this side.
        public async Task ReadUntilClosedAsync(CancellationToken ct)
        {
            var buffer = new byte[4096];
            try
            {
                while (await _tcp.GetStream().ReadAsync(buffer, ct) > 0)
                {
                }
            }
            catch (IOException)
            {
                // reset instead of FIN: closed all the same
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _streams.DisposeAsync();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Security.Cryptography.CryptographicException)
            {
                // the server has already closed the socket
            }

            _tcp.Dispose();
        }
    }
}

/// <summary>
/// A started <see cref="LegacyClipboardChannelServer"/> whose transfers land
/// in <see cref="Received"/>; disposing it stops the server and waits for
/// <see cref="LegacyClipboardChannelServer.RunAsync"/> to return.
/// </summary>
internal sealed class RunningClipboardServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _run;

    private RunningClipboardServer(
        LegacyClipboardChannelServer server, Func<LegacyClipboardTransfer, Task>? onTransfer)
    {
        Server = server;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _run = server.RunAsync(
            async (transfer, _) =>
            {
                if (onTransfer is not null)
                {
                    await onTransfer(transfer);
                }

                Received.Writer.TryWrite(transfer);
            },
            _stop.Token);
    }

    public LegacyClipboardChannelServer Server { get; }

    public Channel<LegacyClipboardTransfer> Received { get; } = Channel.CreateUnbounded<LegacyClipboardTransfer>();

    public IPEndPoint EndPoint => Server.LocalEndPoint;

    public static RunningClipboardServer Start(
        LegacyPeerLite context,
        ILogger? log = null,
        Func<IPAddress, bool>? validator = null,
        LegacyClipboardLimits? limits = null,
        Func<LegacyClipboardTransfer, Task>? onTransfer = null,
        InboundThrottle? throttle = null)
    {
        var server = new LegacyClipboardChannelServer(
            context, new IPEndPoint(IPAddress.Loopback, 0), log, validator, limits, throttle);
        server.Start();
        return new RunningClipboardServer(server, onTransfer);
    }

    public async Task<LegacyClipboardTransfer> NextAsync(CancellationToken ct) =>
        await Received.Reader.ReadAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Server.DisposeAsync();
        await _run.WaitAsync(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }
}
