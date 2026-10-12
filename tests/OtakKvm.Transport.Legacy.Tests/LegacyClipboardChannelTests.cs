using System.Net;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Transport.Legacy.Tests;

public sealed class LegacyClipboardHeaderTests
{
    [Fact]
    public void RoundTrip_Image()
    {
        var header = new LegacyClipboardHeader(1_234_567, "image");
        var bytes = header.ToBytes();
        Assert.Equal(LegacyClipboardHeader.WireSize, bytes.Length);

        var parsed = LegacyClipboardHeader.TryParse(bytes);
        Assert.NotNull(parsed);
        Assert.Equal(1_234_567, parsed!.DataSize);
        Assert.Equal("image", parsed.Label);
    }

    [Fact]
    public void RoundTrip_FilePath()
    {
        var header = new LegacyClipboardHeader(42, @"C:\tmp\hello.txt");
        var parsed = LegacyClipboardHeader.TryParse(header.ToBytes());
        Assert.NotNull(parsed);
        Assert.Equal(42, parsed!.DataSize);
        Assert.Equal(@"C:\tmp\hello.txt", parsed.Label);
    }

    [Fact]
    public void TryParse_Malformed_ReturnsNull()
    {
        // A buffer with no '*' separator is malformed.
        var junk = System.Text.Encoding.Unicode.GetBytes("no-separator");
        var buffer = new byte[LegacyClipboardHeader.WireSize];
        Array.Copy(junk, buffer, junk.Length);
        Assert.Null(LegacyClipboardHeader.TryParse(buffer));
    }

    [Fact]
    public void TryParse_NonNumericSize_ReturnsNull()
    {
        var junk = System.Text.Encoding.Unicode.GetBytes("abc*image");
        var buffer = new byte[LegacyClipboardHeader.WireSize];
        Array.Copy(junk, buffer, junk.Length);
        Assert.Null(LegacyClipboardHeader.TryParse(buffer));
    }

    [Fact]
    public void TryParse_ShortBuffer_ReturnsNull()
    {
        var small = new byte[100];
        Assert.Null(LegacyClipboardHeader.TryParse(small));
    }
}

public sealed class LegacyClipboardChannelTests
{
    [Fact]
    public async Task Loopback_Text()
    {
        var ctx = new LegacyPeerLite(
            new MachineId(0x11223344),
            "test-host",
            "xT3,hA3\\cA6>mP2^",
            MwbCompat.Garage);

        await using var server = new LegacyClipboardChannelServer(
            ctx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var endpoint = server.LocalEndPoint;

        var payload = System.Text.Encoding.UTF8.GetBytes("hello clipboard");
        var header = new LegacyClipboardHeader(payload.Length, "text");

        var acceptTask = server.AcceptOneAsync(TestContext.Current.CancellationToken);

        var client = new LegacyClipboardChannelClient(ctx);
        await client.SendAsync(endpoint, header, payload,
            push: true, ct: TestContext.Current.CancellationToken);

        var transfer = await acceptTask;
        Assert.Equal(payload.Length, transfer.Header.DataSize);
        Assert.Equal("text", transfer.Header.Label);
        Assert.Equal(payload, transfer.Payload);
        Assert.Equal(0x11223344u, (uint)transfer.PeerId.Value);
        Assert.Equal("test-host", transfer.PeerName);
    }

    [Fact]
    public async Task Loopback_LargeImage()
    {
        var ctx = new LegacyPeerLite(
            new MachineId(0xDEADBEEF),
            "big-sender",
            "xT3,hA3\\cA6>mP2^",
            MwbCompat.Garage);

        await using var server = new LegacyClipboardChannelServer(
            ctx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var endpoint = server.LocalEndPoint;

        // 2 MiB of deterministic bytes — above the 1MiB threshold where MWB
        // switches from ClipboardImage packets on 15101 to the 15100 channel.
        var payload = new byte[2 * 1024 * 1024];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        var header = new LegacyClipboardHeader(payload.Length, "image");
        var acceptTask = server.AcceptOneAsync(TestContext.Current.CancellationToken);

        var client = new LegacyClipboardChannelClient(ctx);
        await client.SendAsync(endpoint, header, payload,
            push: true, ct: TestContext.Current.CancellationToken);

        var transfer = await acceptTask;
        Assert.Equal(payload.Length, transfer.Header.DataSize);
        Assert.Equal("image", transfer.Header.Label);
        Assert.Equal(payload, transfer.Payload);
    }

    [Fact]
    public async Task OneServer_ReceivesFromSendersOfEveryScheme()
    {
        // Test value only; not a real security code.
        const string code = "clipboard-scheme-code-01";
        var ct = TestContext.Current.CancellationToken;

        // Configured Garage: the PowerToys schemes are only reached by detection.
        var serverCtx = new LegacyPeerLite(new MachineId(0x0A0B0C0D), "receiver", code, MwbCompat.Garage);
        await using var server = new LegacyClipboardChannelServer(
            serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();

        // An odd length, so the last cipher block carries zero padding.
        var payload = new byte[100_003];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 7) & 0xFF);
        }

        foreach (var compat in Enum.GetValues<MwbCompat>())
        {
            var senderCtx = new LegacyPeerLite(new MachineId(0x55660000u + (uint)compat), $"sender-{compat}", code, compat);
            var header = new LegacyClipboardHeader(payload.Length, "file:report.bin");
            var acceptTask = server.AcceptOneAsync(ct);

            await new LegacyClipboardChannelClient(senderCtx).SendAsync(
                server.LocalEndPoint, header, payload, push: true, ct: ct);

            var transfer = await acceptTask;
            transfer.Header.DataSize.ShouldBe(payload.Length, $"{compat}");
            transfer.Header.Label.ShouldBe("file:report.bin", $"{compat}");
            transfer.Payload.ShouldBe(payload, $"{compat}");
            transfer.PeerName.ShouldBe($"sender-{compat}");
        }
    }
}
