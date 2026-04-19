using System.Net;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyClipboardTests
{
    [Fact]
    public void Encode_Decode_RoundTripsAsciiText()
    {
        var selfId = new MachineId(0xAABBCCDDu);
        var packets = LegacyClipboardFraming.Encode(
            "hello world",
            selfId,
            MachineId.None,
            FakePacketIdProvider());

        packets.Count.ShouldBeGreaterThan(1);
        packets[^1].Type.ShouldBe(LegacyPackageType.ClipboardDataEnd);

        foreach (var p in packets)
        {
            p.Src.ShouldBe(selfId.Value);
        }

        var decoded = LegacyClipboardFraming.Decode(packets);
        decoded.ShouldBe("hello world");
    }

    [Fact]
    public void Encode_Decode_RoundTripsUnicode()
    {
        var packets = LegacyClipboardFraming.Encode(
            "こんにちは 🌏 otak-kvm",
            new MachineId(0x1u),
            MachineId.None,
            FakePacketIdProvider());
        var decoded = LegacyClipboardFraming.Decode(packets);
        decoded.ShouldBe("こんにちは 🌏 otak-kvm");
    }

    [Fact]
    public void Encode_EmptyString_StillEmitsOneChunkAndTerminator()
    {
        var packets = LegacyClipboardFraming.Encode(
            string.Empty,
            new MachineId(0x1u),
            MachineId.None,
            FakePacketIdProvider());

        packets.Count.ShouldBe(2);
        packets[0].Type.ShouldBe(LegacyPackageType.ClipboardText);
        packets[1].Type.ShouldBe(LegacyPackageType.ClipboardDataEnd);
        LegacyClipboardFraming.Decode(packets).ShouldBe(string.Empty);
    }

    [Fact]
    public void Encode_LongText_ProducesExpectedChunkCount()
    {
        // 48 bytes per chunk = 24 UTF-16 code units. 100 ASCII chars = 200 UTF-16
        // bytes → ceil(200 / 48) = 5 ClipboardText + 1 ClipboardDataEnd.
        var text = new string('a', 100);
        var packets = LegacyClipboardFraming.Encode(
            text,
            new MachineId(0x1u),
            MachineId.None,
            FakePacketIdProvider());

        packets.Count.ShouldBe(6);
        packets.Count(p => p.Type == LegacyPackageType.ClipboardText).ShouldBe(5);
        packets[^1].Type.ShouldBe(LegacyPackageType.ClipboardDataEnd);
        LegacyClipboardFraming.Decode(packets).ShouldBe(text);
    }

    [Fact]
    public void Reassembler_StreamingConsumption_EmitsOneEvent()
    {
        var packets = LegacyClipboardFraming.Encode(
            "abc",
            new MachineId(0x42u),
            MachineId.None,
            FakePacketIdProvider());

        var reassembler = new LegacyClipboardReassembler();
        ClipboardTextEvent? finished = null;

        foreach (var p in packets)
        {
            var outcome = reassembler.TryConsume(p, timestampUnixNs: 42);
            if (outcome is not null)
            {
                finished.ShouldBeNull();
                finished = outcome;
            }
        }

        finished.ShouldNotBeNull();
        finished.Text.ShouldBe("abc");
        finished.Origin.Value.ShouldBe(0x42u);
        finished.TimestampUnixNs.ShouldBe(42);
        reassembler.HasPartial.ShouldBeFalse();
    }

    [Fact]
    public void Reassembler_InterleavedNonClipboardPackets_AreIgnored()
    {
        var packets = LegacyClipboardFraming.Encode(
            "xyz",
            new MachineId(0x1u),
            MachineId.None,
            FakePacketIdProvider());

        var reassembler = new LegacyClipboardReassembler();
        reassembler.TryConsume(packets[0], 0);
        // Some unrelated packet arrives in the middle:
        reassembler.TryConsume(
            new LegacyDATA { Type = LegacyPackageType.Heartbeat },
            0).ShouldBeNull();
        reassembler.TryConsume(packets[1], 0).ShouldNotBeNull()
            .Text.ShouldBe("xyz");
    }

    [Fact]
    public async Task ClientSendsClipboardTextToServer_OverControlPort()
    {
        const string Code = "1234567890ABCDEF";
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(
            new MachineId(0xBBBB2222u), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        await using var server = new LegacyTcpServer(
            serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var connectTask = LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, clientCtx, ct: cts.Token);
        var acceptTask = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var clientPeer = await connectTask;
        await using var serverPeer = await acceptTask;

        await clientPeer.SendAsync(
            new ClipboardTextEvent
            {
                Origin = clientCtx.SelfId,
                Target = MachineId.None,
                TimestampUnixNs = clock.UnixNanosNow(),
                Text = "clipboard streamed over control port",
            },
            cts.Token);

        // Skip Hello / Heartbeat keep-alive frames; wait for the clipboard.
        ClipboardTextEvent? clip = null;
        while (clip is null)
        {
            var received = await serverPeer.Incoming.ReadAsync(cts.Token);
            clip = received as ClipboardTextEvent;
        }

        clip.Text.ShouldBe("clipboard streamed over control port");
        clip.Origin.ShouldBe(clientCtx.SelfId);
    }

    private static Func<int> FakePacketIdProvider()
    {
        var id = 0;
        return () => ++id;
    }
}
