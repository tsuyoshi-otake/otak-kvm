using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// otak-kvm against <see cref="PowerToysSaltedReference"/>, an independent
/// re-implementation of PowerToys MWB v0.101's stream encryption, in both
/// dialling directions.
/// </summary>
public sealed class PowerToysSaltedInteropTests
{
    // Test value only. Its SHA-512 magic chain carries out of bit 23, so a
    // '|'-packed magic would reject every frame of this conversation.
    private const string Code = "otak-kvm-magic-test-0002";

    private static readonly MachineId OtakId = new(0xAAAA1111);
    private static readonly MachineId ReferenceId = new(0xCCCC3333);

    [Theory]
    [InlineData(MwbCompat.Garage)]
    [InlineData(MwbCompat.PowerToys)]
    [InlineData(MwbCompat.PowerToysSalted)]
    public async Task Reference_DialsLegacyTcpServer_HandshakeCompletesAsSalted(MwbCompat configured)
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        var serverCtx = new LegacyPeerContext(OtakId, "OTAK-SERVER", Code, new SystemClock(), configured);
        await using var server = new LegacyTcpServer(serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, cts.Token);
        var network = tcp.GetStream();
        using var reference = await Task.Run(() => new PowerToysSaltedEndpoint(network, Code), cts.Token);
        var magic = PowerToysSaltedReference.Get24BitHash(Code);

        var result = await LegacyHandshake.PerformClientAsync(
            new LegacyFrameReader(reference.Decrypted, magic),
            new LegacyFrameWriter(reference.Encrypted, magic),
            ReferenceId, "PT-CLIENT", cts.Token);

        result.Outcome.ShouldBe(HandshakeOutcome.Ok, result.ErrorDetail);
        result.RemoteId.ShouldBe(OtakId);
        result.RemoteName.ShouldBe("OTAK-SERVER");

        await using var serverPeer = await server.AcceptedPeers.ReadAsync(cts.Token);
        serverPeer.Compat.ShouldBe(MwbCompat.PowerToysSalted);
        serverPeer.Id.ShouldBe(ReferenceId);
        serverPeer.DisplayName.ShouldBe("PT-CLIENT");
    }

    [Fact]
    public async Task LegacyPeer_DialsReference_HandshakeCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var magic = PowerToysSaltedReference.Get24BitHash(Code);

            // PowerToys' accepting side also writes its header, random block
            // and Handshake packets before it reads anything.
            var referenceSide = Task.Run(async () =>
            {
                var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                var endpoint = new PowerToysSaltedEndpoint(tcp.GetStream(), Code);
                var result = await LegacyHandshake.PerformServerAsync(
                    new LegacyFrameReader(endpoint.Decrypted, magic),
                    new LegacyFrameWriter(endpoint.Encrypted, magic),
                    ReferenceId, "PT-SERVER", cts.Token);
                return (tcp, endpoint, result);
            }, cts.Token);

            var clientCtx = new LegacyPeerContext(
                OtakId, "OTAK-CLIENT", Code, new SystemClock(), MwbCompat.PowerToysSalted);
            var otak = await LegacyPeer.ConnectAsync("127.0.0.1", port, clientCtx, ct: cts.Token);
            var (tcp, endpoint, result) = await referenceSide;
            try
            {
                otak.Compat.ShouldBe(MwbCompat.PowerToysSalted);
                otak.Id.ShouldBe(ReferenceId);
                otak.DisplayName.ShouldBe("PT-SERVER");

                result.Outcome.ShouldBe(HandshakeOutcome.Ok, result.ErrorDetail);
                result.RemoteId.ShouldBe(OtakId);
                result.RemoteName.ShouldBe("OTAK-CLIENT");
            }
            finally
            {
                // Either side closing first may reset the other; otak's
                // dispose and the reference endpoint's both tolerate that.
                await otak.DisposeAsync();
                endpoint.Dispose();
                tcp.Dispose();
            }
        }
        finally
        {
            listener.Stop();
        }
    }
}
