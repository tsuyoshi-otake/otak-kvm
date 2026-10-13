using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The Ids of the packets otak-kvm writes after a handshake, read by a
/// PowerToys-salted reference endpoint and checked the way MWB checks them
/// (#46).
/// </summary>
public sealed class LegacyPacketIdTests
{
    // Test value only.
    private const string Code = "otak-kvm-magic-test-0002";

    private static readonly MachineId OtakId = new(0xAAAA1111);
    private static readonly MachineId ReferenceId = new(0xCCCC3333);

    [Fact]
    public async Task EveryPacketOfTwoSessionsInARow_PassesMwbsRecentIdCheck()
    {
        // MWB's Receiver.PreProcess drops a packet whose Id is among the last
        // 50 it processed from any connection; the list starts as zeros. The
        // Hello that tells MWB this host's name, and the input after it, must
        // all get through, also from a second session to the same machine.
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        var mwb = new MwbRecentPackageIds();

        for (var session = 0; session < 2; session++)
        {
            foreach (var id in await PacketIdsOfOneSessionAsync(cts.Token))
            {
                mwb.Process(id).ShouldBeTrue($"session {session + 1}: Id {id} is dropped as a repeat");
            }
        }
    }

    [Fact]
    public void TheModel_DropsAnIdItProcessedRecently_AndZero()
    {
        var mwb = new MwbRecentPackageIds();
        mwb.Process(0).ShouldBeFalse();
        mwb.Process(7).ShouldBeTrue();
        mwb.Process(7).ShouldBeFalse();
        for (var id = 100; id < 150; id++)
        {
            mwb.Process(id).ShouldBeTrue();
        }

        mwb.Process(7).ShouldBeTrue();
    }

    // The Ids of the Hello and of two mouse packets, plus anything else
    // MWB checks that came before them (a Heartbeat).
    private static async Task<List<int>> PacketIdsOfOneSessionAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var magic = PowerToysSaltedReference.Get24BitHash(Code);
            var referenceSide = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync(ct);
                using var endpoint = new PowerToysSaltedEndpoint(tcp.GetStream(), Code);
                var reader = new LegacyFrameReader(endpoint.Decrypted, magic);
                var result = await LegacyHandshake.PerformServerAsync(
                    reader, new LegacyFrameWriter(endpoint.Encrypted, magic), ReferenceId, "PT-SERVER", ct);
                result.Outcome.ShouldBe(HandshakeOutcome.Ok, result.ErrorDetail);

                var ids = new List<int>();
                var hello = false;
                var mice = 0;
                while (!hello || mice < 2)
                {
                    var frame = await reader.ReadAsync(ct);
                    frame.Outcome.ShouldBe(FrameReadOutcome.Valid);
                    var type = frame.Packet.Type;
                    if (type is LegacyPackageType.Handshake or LegacyPackageType.HandshakeAck
                        or LegacyPackageType.ClipboardText or LegacyPackageType.ClipboardImage)
                    {
                        continue;
                    }

                    ids.Add(frame.Packet.Id);
                    hello |= type == LegacyPackageType.Hello;
                    mice += type == LegacyPackageType.Mouse ? 1 : 0;
                }

                return ids;
            }, ct);

            var context = new LegacyPeerContext(
                OtakId, "OTAK-CLIENT", Code, new SystemClock(), MwbCompat.PowerToysSalted, SendKeepAlive: true);
            await using var otak = await LegacyPeer.ConnectAsync("127.0.0.1", port, context, ct: ct);
            for (var i = 0; i < 2; i++)
            {
                await otak.SendAsync(
                    new MouseMoveEvent
                    {
                        Origin = OtakId,
                        Target = ReferenceId,
                        TimestampUnixNs = 0,
                        DeltaX = 1,
                        DeltaY = 1,
                    },
                    ct);
            }

            return await referenceSide;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>A model of MWB's <c>RecentProcessedPackageIDs</c> check in <c>Receiver.PreProcess</c>.</summary>
    private sealed class MwbRecentPackageIds
    {
        private readonly int[] _recent = new int[50];
        private int _index;

        public bool Process(int id)
        {
            if (Array.IndexOf(_recent, id) >= 0)
            {
                return false;
            }

            _index = (_index + 1) % _recent.Length;
            _recent[_index] = id;
            return true;
        }
    }
}
