#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Codec;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #30, client side: a native session ends as a whole when either
/// direction fails, an event this build does not know does not end it, and
/// a server that never answers the hello cannot hold the caller.
/// </summary>
public sealed class QuicPeerSessionEndTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly MachineId ServerId = new(0x1u);
    private static readonly MachineId ClientId = new(0x2u);

    [Fact]
    public async Task WriteFailure_EndsTheSession_AndIncomingCompletes()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=session-end-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=session-end-client");
        await using var server = await RawQuicServer.StartAsync(serverCert, async (connection, ct) =>
        {
            var stream = await AnswerHelloAsync(connection, ct);
            // STOP_SENDING: the client's writes fail while this side keeps
            // its own direction open and silent.
            stream.Abort(QuicAbortDirection.Read, 0x0C);
            await Task.Delay(Timeout.Infinite, ct);
        });
        var log = new DiagnosticLogCapture();
        using var cts = new CancellationTokenSource(Patience);

        await using var peer = await NativeQuicClient.ConnectAsync(
            server.EndPoint, clientCert, ClientId, "CLIENT", log, cts.Token);
        var ended = peer.Incoming.Completion;
        while (!ended.IsCompleted && !cts.IsCancellationRequested)
        {
            try
            {
                await peer.SendAsync(Move(1), cts.Token);
            }
            catch (ChannelClosedException)
            {
                break;   // the session already ended
            }

            await Task.WhenAny(ended, Task.Delay(20, CancellationToken.None));
        }

        await ended.WaitAsync(Patience);
        peer.State.ShouldBe(PeerState.Lost);
        var failure = log.WithId(KvmLogEvents.PumpFailed.Id).ShouldHaveSingleItem();
        failure.Prop<string>("Pump").ShouldBe("Write");
        await Should.ThrowAsync<ChannelClosedException>(async () => await peer.SendAsync(Move(2), CancellationToken.None));
    }

    [Fact]
    public async Task UnknownEventType_IsSkipped_AndTheSessionGoesOn()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=unknown-type-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=unknown-type-client");
        await using var server = await RawQuicServer.StartAsync(serverCert, async (connection, ct) =>
        {
            var stream = await AnswerHelloAsync(connection, ct);
            await stream.WriteAsync(RawFrame("""{"type":"FutureEvent","body":{"x":1}}"""), ct);
            await stream.WriteAsync(RawFrame("""{"type":"OtherFutureEvent","body":{}}"""), ct);
            await stream.WriteAsync(NativeEventCodec.Encode(Move(3) with { Origin = ServerId }), ct);
            await stream.FlushAsync(ct);
            await Task.Delay(Timeout.Infinite, ct);
        });
        var log = new DiagnosticLogCapture();
        using var cts = new CancellationTokenSource(Patience);

        await using var peer = await NativeQuicClient.ConnectAsync(
            server.EndPoint, clientCert, ClientId, "CLIENT", log, cts.Token);
        var received = await peer.Incoming.ReadAsync(cts.Token);

        received.ShouldBeOfType<MouseMoveEvent>().DeltaX.ShouldBe(3);
        peer.State.ShouldBe(PeerState.Connected);
        log.WithId(KvmLogEvents.UnknownEventSkipped.Id).ShouldHaveSingleItem()
            .Prop<string>("Type").ShouldBe("FutureEvent");
        log.WithId(KvmLogEvents.PumpFailed.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task ConnectAsync_ServerThatNeverAnswers_TimesOut()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=silent-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=silent-client");
        await using var server = await RawQuicServer.StartAsync(serverCert, HoldSilentlyAsync);
        using var cts = new CancellationTokenSource(Patience);
        var started = Stopwatch.StartNew();

        await Should.ThrowAsync<TimeoutException>(async () =>
            await NativeQuicClient.ConnectAsync(
                server.EndPoint, clientCert, ClientId, "CLIENT",
                ct: cts.Token, handshakeTimeout: TimeSpan.FromMilliseconds(300)));

        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConnectAsync_CancelledByTheCaller_IsACancellation_NotATimeout()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=silent-server-2");
        using var clientCert = SelfSignedCertificate.Generate("CN=silent-client-2");
        await using var server = await RawQuicServer.StartAsync(serverCert, HoldSilentlyAsync);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var ex = await Should.ThrowAsync<OperationCanceledException>(async () =>
            await NativeQuicClient.ConnectAsync(
                server.EndPoint, clientCert, ClientId, "CLIENT",
                ct: cts.Token, handshakeTimeout: TimeSpan.FromSeconds(30)));

        ex.ShouldNotBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task PairAsync_InviterThatNeverAnswers_TimesOut()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=silent-inviter");
        using var clientCert = SelfSignedCertificate.Generate("CN=silent-joiner");
        await using var server = await RawQuicServer.StartAsync(serverCert, HoldSilentlyAsync);
        var store = new PeerCertificateStore(Path.Combine(Path.GetTempPath(), $"pin-{Guid.NewGuid():N}.json"));
        using var cts = new CancellationTokenSource(Patience);
        var started = Stopwatch.StartNew();

        // Test value only; not a real invitation.
        await Should.ThrowAsync<TimeoutException>(async () =>
            await NativeQuicClient.PairAsync(
                server.EndPoint, clientCert, ClientId, "CLIENT", "000000", store,
                cts.Token, handshakeTimeout: TimeSpan.FromMilliseconds(300)));

        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        store.Snapshot().ShouldBeEmpty();
    }

    [Fact]
    public async Task ConnectAsync_ReplyLongerThan4KiB_IsRefusedWithoutWaitingForIt()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=oversize-reply-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=oversize-reply-client");
        await using var server = await RawQuicServer.StartAsync(serverCert, async (connection, ct) =>
        {
            var stream = await connection.AcceptInboundStreamAsync(ct);
            await NativeEventCodec.DecodeAsync(stream, ct);
            await stream.WriteAsync(NativeQuicServerLimitsTests.LengthPrefix(5000), ct);
            await stream.FlushAsync(ct);
            await Task.Delay(Timeout.Infinite, ct);
        });
        using var cts = new CancellationTokenSource(Patience);

        await Should.ThrowAsync<InvalidDataException>(async () =>
            await NativeQuicClient.ConnectAsync(
                server.EndPoint, clientCert, ClientId, "CLIENT",
                ct: cts.Token, handshakeTimeout: TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task HandshakeTimeout_OutOfRange_IsRefused()
    {
        using var clientCert = SelfSignedCertificate.Generate("CN=range-client");
        var nowhere = new IPEndPoint(IPAddress.Loopback, 9);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await NativeQuicClient.ConnectAsync(
                nowhere, clientCert, ClientId, "CLIENT", handshakeTimeout: TimeSpan.Zero));
    }

    private static Task HoldSilentlyAsync(QuicConnection connection, CancellationToken ct) =>
        Task.Delay(Timeout.Infinite, ct);

    private static async Task<QuicStream> AnswerHelloAsync(QuicConnection connection, CancellationToken ct)
    {
        var stream = await connection.AcceptInboundStreamAsync(ct);
        var hello = (await NativeEventCodec.DecodeAsync(stream, ct)).ShouldBeOfType<PeerHelloEvent>();
        await stream.WriteAsync(NativeEventCodec.Encode(new PeerHelloEvent
        {
            Origin = ServerId,
            Target = hello.Origin,
            TimestampUnixNs = 0,
            DisplayName = "RAW",
            Version = "otak-kvm/1",
        }), ct);
        await stream.FlushAsync(ct);
        return stream;
    }

    private static MouseMoveEvent Move(int dx) => new()
    {
        Origin = ClientId,
        Target = MachineId.None,
        TimestampUnixNs = 0,
        DeltaX = dx,
        DeltaY = 0,
    };

    private static byte[] RawFrame(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        return [.. NativeQuicServerLimitsTests.LengthPrefix((uint)payload.Length), .. payload];
    }

    /// <summary>
    /// A QUIC listener that speaks no otak-kvm by itself: each connection
    /// gets the test's handler, which sends exactly what the test wants.
    /// </summary>
    private sealed class RawQuicServer : IAsyncDisposable
    {
        private readonly QuicListener _listener;
        private readonly Func<QuicConnection, CancellationToken, Task> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<(QuicConnection Connection, Task Handler)> _connections = [];
        private readonly Task _acceptLoop;

        private RawQuicServer(QuicListener listener, Func<QuicConnection, CancellationToken, Task> handler)
        {
            _listener = listener;
            _handler = handler;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public IPEndPoint EndPoint => _listener.LocalEndPoint;

        public static async Task<RawQuicServer> StartAsync(
            X509Certificate2 certificate, Func<QuicConnection, CancellationToken, Task> handler)
        {
            var listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultStreamErrorCode = 0x0A,
                    DefaultCloseErrorCode = 0x0B,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                        RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    },
                }),
            });
            return new RawQuicServer(listener, handler);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                QuicConnection connection;
                try
                {
                    connection = await _listener.AcceptConnectionAsync(_cts.Token);
                }
                catch (Exception)
                {
                    return;   // disposed, or a client failed its handshake: the test sees that itself
                }

                var handler = Task.Run(() => _handler(connection, _cts.Token));
                lock (_connections)
                {
                    _connections.Add((connection, handler));
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            await _listener.DisposeAsync();
            await _acceptLoop;
            (QuicConnection Connection, Task Handler)[] connections;
            lock (_connections)
            {
                connections = [.. _connections];
            }

            foreach (var (connection, handler) in connections)
            {
                try
                {
                    await handler.WaitAsync(Patience);
                }
                catch (Exception)
                {
                    // Cancelled at dispose, or the client went away first.
                }

                await connection.DisposeAsync();
            }

            _cts.Dispose();
        }
    }
}
