using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The legacy listeners end a handshake that never finishes, reach IPv4 and
/// IPv6 clients on the IPv6 wildcard, and log why every inbound connection
/// was accepted or rejected (#8). A stopped server closes the sessions
/// nobody took.
/// </summary>
public sealed class LegacyTcpServerInboundTests
{
    // Test value only; not a real security code.
    private const string Code = "inbound-test-code-0123";

    private static readonly MachineId ServerId = new(0xBBBB2222);
    private static readonly MachineId ClientId = new(0xAAAA1111);

    private readonly ListLogger _log = new();

    [Fact]
    public async Task DetectedClient_ThatNeverFinishesTheHandshake_IsClosedAtTheDeadline()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        var deadline = TimeSpan.FromMilliseconds(500);
        await using var server = StartServer(IPAddress.Loopback, handshakeTimeout: deadline);

        // Passes scheme detection with a real Handshake frame, then never
        // acknowledges the server's handshakes.
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, cts.Token);
        var network = client.GetStream();
        await using var streams = await MwbSecureStreams.OpenAsync(
            network, Code, MwbCompat.Garage, LegacyHandshake.Channel, cts.Token);
        var writer = new LegacyFrameWriter(streams.EncryptStream, streams.Magic);
        var handshake = new LegacyDATA { Type = LegacyPackageType.Handshake, Src = ClientId.Value };
        handshake.WriteMachineName("HOST-A");
        await writer.WriteAsync(handshake, cts.Token);
        await writer.FlushAsync(cts.Token);
        var stopwatch = Stopwatch.StartNew();

        await ReadUntilClosedAsync(network, cts.Token);

        stopwatch.Stop();
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(deadline - TimeSpan.FromMilliseconds(100));
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("HandshakeTimeout");
        entry.Level.ShouldBe(LogLevel.Information);
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Ipv6Loopback_ReachesTheIpv6WildcardListener()
    {
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Skip("IPv6 is not available on this machine.");
        }

        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(IPAddress.IPv6Any);

        await using var client = await LegacyPeer.ConnectAsync(
            "::1", server.LocalEndPoint.Port, ClientContext(), ct: cts.Token);
        await using var accepted = await server.AcceptedPeers.ReadAsync(cts.Token);

        accepted.Id.ShouldBe(ClientId);
        accepted.RemoteEndpoint.ShouldNotBeNull().ShouldStartWith("[::1]:");
        var entry = _log.WithId(1034).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Endpoint").ShouldStartWith("[::1]:");
        entry.Prop<MachineId>("PeerId").ShouldBe(ClientId);
        entry.Prop<string>("Name").ShouldBe("HOST-A");
        entry.Prop<MwbCompat>("Compat").ShouldBe(MwbCompat.Garage);
    }

    [Fact]
    public async Task Ipv4Client_ReachesTheIpv6WildcardListener_AndTheValidatorSeesPlainIpv4()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        var seen = new List<IPAddress>();
        await using var server = StartServer(IPAddress.IPv6Any, address =>
        {
            lock (seen)
            {
                seen.Add(address);
            }

            return true;
        });

        await using var client = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(), ct: cts.Token);
        await using var accepted = await server.AcceptedPeers.ReadAsync(cts.Token);

        lock (seen)
        {
            seen.ShouldBe([IPAddress.Loopback]);
        }

        accepted.RemoteEndpoint.ShouldNotBeNull().ShouldStartWith("127.0.0.1:");
        _log.WithId(1034).ShouldHaveSingleItem().Prop<string>("Endpoint").ShouldStartWith("127.0.0.1:");
        _log.WithId(1033).ShouldBeEmpty();
    }

    [Fact]
    public async Task ClientOutsideTheSubnetPolicy_IsRejectedAsSubnetPolicy()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(IPAddress.IPv6Any, _ => false);

        await Should.ThrowAsync<Exception>(async () =>
            await LegacyPeer.ConnectAsync("127.0.0.1", server.LocalEndPoint.Port, ClientContext(), ct: cts.Token));

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("SubnetPolicy");
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Endpoint").ShouldStartWith("127.0.0.1:");
        _log.WithId(1034).ShouldBeEmpty();
    }

    [Fact]
    public async Task WrongSharedKey_IsRejectedAsUnknownScheme()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(IPAddress.Loopback);

        var wrong = new LegacyPeerContext(ClientId, "HOST-A", "other-test-code-98765", new SystemClock());
        await Should.ThrowAsync<Exception>(async () =>
            await LegacyPeer.ConnectAsync("127.0.0.1", server.LocalEndPoint.Port, wrong, ct: cts.Token));

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("UnknownScheme");
        entry.Level.ShouldBe(LogLevel.Information);
    }

    [Fact]
    public async Task SilentClient_IsRejectedAsDetectTimeout()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(IPAddress.Loopback, detectTimeout: TimeSpan.FromMilliseconds(300));

        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, cts.Token);
        await ReadUntilClosedAsync(silent.GetStream(), cts.Token);

        var entry = await SingleRejectionAsync(cts.Token);
        entry.Prop<string>("Reason").ShouldBe("DetectTimeout");
        entry.Prop<long>("ElapsedMs").ShouldBeGreaterThanOrEqualTo(200);
    }

    [Fact]
    public async Task ClipboardListener_OnTheIpv6Wildcard_AcceptsIpv4AndIpv6()
    {
        var ctx = new LegacyPeerLite(ServerId, "HOST-B", Code, MwbCompat.Garage);
        await using var server = new LegacyClipboardChannelServer(ctx, new IPEndPoint(IPAddress.IPv6Any, 0));
        server.Start();
        var ct = TestContext.Current.CancellationToken;

        using var v4 = new TcpClient(AddressFamily.InterNetwork);
        await v4.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, ct);
        v4.Connected.ShouldBeTrue();

        if (Socket.OSSupportsIPv6)
        {
            using var v6 = new TcpClient(AddressFamily.InterNetworkV6);
            await v6.ConnectAsync(IPAddress.IPv6Loopback, server.LocalEndPoint.Port, ct);
            v6.Connected.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task DisposeAsync_ClosesAnAcceptedPeerNobodyRead()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(IPAddress.Loopback);
        await using var client = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(), ct: cts.Token);
        while (server.AcceptedPeers.Count == 0)
        {
            await Task.Delay(10, cts.Token);
        }

        await server.DisposeAsync();

        // The queued session had no owner; left open, the client would keep
        // talking to a server that has stopped.
        await client.Incoming.Completion.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
    }

    private LegacyTcpServer StartServer(
        IPAddress address,
        Func<IPAddress, bool>? validator = null,
        TimeSpan? detectTimeout = null,
        TimeSpan? handshakeTimeout = null)
    {
        var ctx = new LegacyPeerContext(ServerId, "HOST-B", Code, new SystemClock(), InboundIpValidator: validator);
        var server = new LegacyTcpServer(
            ctx, new IPEndPoint(address, 0), _log, detectTimeout, handshakeTimeout);
        server.Start();
        return server;
    }

    private static LegacyPeerContext ClientContext() =>
        new(ClientId, "HOST-A", Code, new SystemClock());

    // The rejection is logged after the socket closes, so the client can see
    // the close first.
    private async Task<ListLogger.Entry> SingleRejectionAsync(CancellationToken ct)
    {
        while (_log.WithId(1033).Count == 0)
        {
            await Task.Delay(20, ct);
        }

        await Task.Delay(100, ct);
        return _log.WithId(1033).ShouldHaveSingleItem();
    }

    // Keeps reading what the server writes, so the close the client sees is
    // the server's and never an RST caused by unread bytes on this side.
    private static async Task ReadUntilClosedAsync(Stream network, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (await network.ReadAsync(buffer, ct) > 0)
            {
            }
        }
        catch (IOException)
        {
            // reset instead of FIN: closed all the same
        }
    }

    private static CancellationTokenSource Timeout(TimeSpan after)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(after);
        return cts;
    }
}
