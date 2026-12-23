using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// One <see cref="LegacyTcpServer"/> serves clients of every
/// <see cref="MwbCompat"/> whatever its configured compat, and rejects
/// clients it cannot decode in bounded time.
/// </summary>
public sealed class LegacyTcpServerSchemeDetectionTests
{
    // Test value only; not a real security code.
    private const string Code = "scheme-detect-code-0123";

    private static readonly MachineId ServerId = new(0xBBBB2222);
    private static readonly MachineId ClientId = new(0xAAAA1111);

    public static TheoryData<MwbCompat, MwbCompat> ConfiguredByClient()
    {
        var data = new TheoryData<MwbCompat, MwbCompat>();
        foreach (var configured in Enum.GetValues<MwbCompat>())
        {
            foreach (var client in Enum.GetValues<MwbCompat>())
            {
                data.Add(configured, client);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ConfiguredByClient))]
    public async Task Server_HandshakesWithClientOfAnyScheme(MwbCompat configured, MwbCompat client)
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(configured);

        var clientCtx = new LegacyPeerContext(ClientId, "HOST-A", Code, new SystemClock(), client);
        await using var clientPeer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, clientCtx, ct: cts.Token);
        await using var serverPeer = await server.AcceptedPeers.ReadAsync(cts.Token);

        clientPeer.State.ShouldBe(PeerState.Connected);
        serverPeer.State.ShouldBe(PeerState.Connected);
        clientPeer.Compat.ShouldBe(client);
        serverPeer.Compat.ShouldBe(client);
        clientPeer.Id.ShouldBe(ServerId);
        serverPeer.Id.ShouldBe(ClientId);
    }

    [Theory]
    [InlineData(MwbCompat.Garage)]
    [InlineData(MwbCompat.PowerToys)]
    [InlineData(MwbCompat.PowerToysSalted)]
    [InlineData(MwbCompat.PowerToysAuthenticated)]
    public async Task WrongCode_IsRejected_AndServerKeepsAccepting(MwbCompat client)
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        await using var server = StartServer(MwbCompat.Garage);
        var port = server.LocalEndPoint.Port;

        var wrongCtx = new LegacyPeerContext(
            ClientId, "HOST-A", "wrong-code-0123456789", new SystemClock(), client);
        await Should.ThrowAsync<Exception>(async () =>
            await LegacyPeer.ConnectAsync("127.0.0.1", port, wrongCtx, ct: cts.Token));
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();

        var rightCtx = new LegacyPeerContext(ClientId, "HOST-A", Code, new SystemClock(), client);
        await using var clientPeer = await LegacyPeer.ConnectAsync("127.0.0.1", port, rightCtx, ct: cts.Token);
        await using var serverPeer = await server.AcceptedPeers.ReadAsync(cts.Token);
        serverPeer.Compat.ShouldBe(client);
    }

    [Fact]
    public async Task SilentClient_IsDroppedWithinDetectTimeout()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(20));
        var detectTimeout = TimeSpan.FromMilliseconds(500);
        await using var server = StartServer(MwbCompat.Garage, detectTimeout);

        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, cts.Token);
        var stopwatch = Stopwatch.StartNew();

        // The server never writes before it has identified the scheme, so the
        // only thing this read can observe is the server closing the socket.
        var buffer = new byte[1];
        int read;
        try
        {
            read = await silent.GetStream().ReadAsync(buffer, cts.Token);
        }
        catch (IOException)
        {
            read = 0; // reset instead of FIN: dropped all the same
        }

        stopwatch.Stop();
        read.ShouldBe(0);
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();
    }

    private static LegacyTcpServer StartServer(MwbCompat configured, TimeSpan? detectTimeout = null)
    {
        var ctx = new LegacyPeerContext(ServerId, "HOST-B", Code, new SystemClock(), configured);
        var server = new LegacyTcpServer(ctx, new IPEndPoint(IPAddress.Loopback, 0), detectTimeout: detectTimeout);
        server.Start();
        return server;
    }

    private static CancellationTokenSource Timeout(TimeSpan after)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(after);
        return cts;
    }
}
