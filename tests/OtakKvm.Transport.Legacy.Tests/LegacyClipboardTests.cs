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
    public void Encode_EmptyString_RoundTrips()
    {
        var packets = LegacyClipboardFraming.Encode(
            string.Empty,
            new MachineId(0x1u),
            MachineId.None,
            FakePacketIdProvider());

        packets[0].Type.ShouldBe(LegacyPackageType.ClipboardText);
        packets[^1].Type.ShouldBe(LegacyPackageType.ClipboardDataEnd);
        LegacyClipboardFraming.Decode(packets).ShouldBe(string.Empty);
    }

    [Fact]
    public void Encode_ChunksTheDeflatePayloadInto48ByteBodies()
    {
        // The chunk bodies, concatenated, are the codec payload followed by
        // zero padding up to a multiple of 48 bytes.
        var text = string.Concat(Enumerable.Range(0, 400).Select(i => (char)(0x3041 + (i * 7 % 80))));
        var expected = MwbClipboardTextCodec.Encode(text);
        var packets = LegacyClipboardFraming.Encode(
            text,
            new MachineId(0x1u),
            MachineId.None,
            FakePacketIdProvider());

        var chunks = packets.Where(p => p.Type == LegacyPackageType.ClipboardText).ToArray();
        chunks.Length.ShouldBe((expected.Length + 47) / 48);
        var body = new byte[chunks.Length * 48];
        for (var i = 0; i < chunks.Length; i++)
        {
            chunks[i].ReadClipboardChunk(body.AsSpan(i * 48, 48));
        }

        body.AsSpan(0, expected.Length).ToArray().ShouldBe(expected);
        body.AsSpan(expected.Length).ToArray().ShouldAllBe(b => b == 0);
        LegacyClipboardFraming.Decode(packets).ShouldBe(text);
    }

    [Fact]
    public void Encode_TextOverTheInlineLimit_ReturnsNoPackets()
    {
        // Random text barely compresses, so 2 MiB of UTF-16 stays over 1 MiB.
        var rng = new Random(7);
        var text = new string(Enumerable.Range(0, 1024 * 1024).Select(_ => (char)rng.Next(0x4E00, 0x9FFF)).ToArray());

        LegacyClipboardFraming.Encode(text, new MachineId(0x1u), MachineId.None, FakePacketIdProvider())
            .ShouldBeEmpty();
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
                finished = outcome.ShouldBeOfType<ClipboardTextEvent>();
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
        reassembler.TryConsume(packets[1], 0).ShouldBeOfType<ClipboardTextEvent>()
            .Text.ShouldBe("xyz");
    }

    [Fact]
    public void Reassembler_UndecodablePayload_DropsItAndReportsTheSize()
    {
        var garbage = new LegacyDATA { Type = LegacyPackageType.ClipboardText, Src = 0x7u };
        Span<byte> body = stackalloc byte[LegacyDATA.ClipboardChunkSize];
        body.Fill(0xFF);
        garbage.WriteClipboardChunk(body);

        var reassembler = new LegacyClipboardReassembler();
        reassembler.TryConsume(garbage, 0).ShouldBeNull();
        reassembler.TryConsume(new LegacyDATA { Type = LegacyPackageType.ClipboardDataEnd }, 0).ShouldBeNull();

        reassembler.LastDroppedBytes.ShouldBe(LegacyDATA.ClipboardChunkSize);
        reassembler.LastDrop.ShouldNotBeNull().Failure.ShouldBe(MwbClipboardDecodeFailure.InvalidDeflate);
        reassembler.HasPartial.ShouldBeFalse();
    }

    [Fact]
    public void Reassembler_Drop_ReportsChunkHeaders_WithoutContent()
    {
        // Two chunks from the sender (Id 10, 11), then one from another Src
        // with an Id jump: the drop record names the misassembly.
        LegacyDATA Chunk(uint src, int id)
        {
            var p = new LegacyDATA { Type = LegacyPackageType.ClipboardText, Src = src, Id = id };
            Span<byte> body = stackalloc byte[LegacyDATA.ClipboardChunkSize];
            body.Fill(0xFF);
            p.WriteClipboardChunk(body);
            return p;
        }

        var reassembler = new LegacyClipboardReassembler();
        reassembler.TryConsume(Chunk(0x7u, 10), 0);
        reassembler.TryConsume(Chunk(0x7u, 11), 0);
        reassembler.TryConsume(Chunk(0x9u, 20), 0);
        reassembler.TryConsume(new LegacyDATA { Type = LegacyPackageType.ClipboardDataEnd }, 0).ShouldBeNull();

        reassembler.LastDrop.ShouldBe(new LegacyClipboardDrop(
            LegacyClipboardKind.Text,
            Bytes: 3 * LegacyDATA.ClipboardChunkSize,
            Chunks: 3,
            Failure: MwbClipboardDecodeFailure.InvalidDeflate,
            FirstSrc: 0x7u,
            FirstPacketId: 10,
            IdGaps: 1,
            ForeignSrcChunks: 1));
    }

    [Fact]
    public void Reassembler_TransferOverTheInlineLimit_IsDroppedWithoutUnboundedBuffering()
    {
        var chunk = new LegacyDATA { Type = LegacyPackageType.ClipboardText, Src = 0x7u };
        var reassembler = new LegacyClipboardReassembler();
        var chunksPastLimit = (LegacyClipboardFraming.MaxInlineBytes / LegacyDATA.ClipboardChunkSize) + 10;
        for (var i = 0; i < chunksPastLimit; i++)
        {
            reassembler.TryConsume(chunk, 0).ShouldBeNull();
        }

        reassembler.TryConsume(new LegacyDATA { Type = LegacyPackageType.ClipboardDataEnd }, 0).ShouldBeNull();
        reassembler.LastDroppedBytes.ShouldBeGreaterThanOrEqualTo(LegacyClipboardFraming.MaxInlineBytes);
        reassembler.LastDroppedBytes.ShouldBeLessThan(LegacyClipboardFraming.MaxInlineBytes + LegacyDATA.ClipboardChunkSize);
        reassembler.LastDrop.ShouldNotBeNull().Failure.ShouldBe(MwbClipboardDecodeFailure.TooLarge);

        // The next transfer starts clean.
        var next = LegacyClipboardFraming.Encode("after", new MachineId(0x7u), MachineId.None, FakePacketIdProvider());
        ClipboardTextEvent? done = null;
        foreach (var p in next)
        {
            done ??= (ClipboardTextEvent?)reassembler.TryConsume(p, 0);
        }

        done.ShouldNotBeNull().Text.ShouldBe("after");
        reassembler.LastDroppedBytes.ShouldBe(0);
        reassembler.LastDrop.ShouldBeNull();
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
