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

    [Theory]
    [InlineData("text", LegacyClipboardKind.Text, null)]
    [InlineData("image", LegacyClipboardKind.Image, null)]
    [InlineData("file:report.bin", LegacyClipboardKind.File, "report.bin")]
    [InlineData(@"file:\report.bin", LegacyClipboardKind.File, "report.bin")]
    [InlineData(@"file:..\x", LegacyClipboardKind.File, @"..\x")]
    [InlineData(@"C:\tmp\hello.txt", LegacyClipboardKind.Other, null)]
    public void Kind_AndFileName_ComeFromTheLabel(string label, LegacyClipboardKind kind, string? fileName)
    {
        var header = new LegacyClipboardHeader(1, label);

        header.Kind.ShouldBe(kind);
        header.FileName.ShouldBe(fileName);
    }

    [Fact]
    public void ForFile_RoundTripsTheName()
    {
        var parsed = LegacyClipboardHeader.TryParse(LegacyClipboardHeader.ForFile(7, "a b.txt").ToBytes());

        parsed.ShouldNotBeNull().Kind.ShouldBe(LegacyClipboardKind.File);
        parsed.FileName.ShouldBe("a b.txt");
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(LegacyClipboardHeader.MaxDataSize, true)]
    [InlineData(LegacyClipboardHeader.MaxDataSize + 1, false)]
    [InlineData(long.MaxValue, false)]
    public void HasAcceptableSize_AllowsZeroTo100MB(long size, bool acceptable)
    {
        var parsed = LegacyClipboardHeader.TryParse(new LegacyClipboardHeader(size, "file:x").ToBytes());

        parsed.ShouldNotBeNull().HasAcceptableSize.ShouldBe(acceptable);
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
            "Test-Code\\123456",
            MwbCompat.Garage);

        await using var server = RunningClipboardServer.Start(ctx);
        var endpoint = server.EndPoint;

        var payload = System.Text.Encoding.UTF8.GetBytes("hello clipboard");
        var header = new LegacyClipboardHeader(payload.Length, "text");

        var client = new LegacyClipboardChannelClient(ctx);
        await client.SendAsync(endpoint, header, payload,
            TestContext.Current.CancellationToken);

        var transfer = await server.NextAsync(TestContext.Current.CancellationToken);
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
            "Test-Code\\123456",
            MwbCompat.Garage);

        await using var server = RunningClipboardServer.Start(ctx);
        var endpoint = server.EndPoint;

        // 2 MiB of deterministic bytes — above the 1MiB threshold where MWB
        // switches from ClipboardImage packets on 15101 to the 15100 channel.
        var payload = new byte[2 * 1024 * 1024];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        var header = new LegacyClipboardHeader(payload.Length, "image");

        var client = new LegacyClipboardChannelClient(ctx);
        await client.SendAsync(endpoint, header, payload,
            TestContext.Current.CancellationToken);

        var transfer = await server.NextAsync(TestContext.Current.CancellationToken);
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
        await using var server = RunningClipboardServer.Start(serverCtx);

        // An odd length, so the last cipher block carries zero padding.
        var payload = new byte[100_003];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 7) & 0xFF);
        }

        foreach (var compat in Enum.GetValues<MwbCompat>())
        {
            var senderCtx = new LegacyPeerLite(new MachineId(0x55660000u + (uint)compat), $"sender-{compat}", code, compat);
            var header = LegacyClipboardHeader.ForFile(payload.Length, "report.bin");

            await new LegacyClipboardChannelClient(senderCtx).SendAsync(
                server.EndPoint, header, payload, ct);

            var transfer = await server.NextAsync(ct);
            transfer.Header.DataSize.ShouldBe(payload.Length, $"{compat}");
            transfer.Header.Label.ShouldBe(@"file:\report.bin", $"{compat}");
            transfer.Payload.ShouldBe(payload, $"{compat}");
            transfer.PeerName.ShouldBe($"sender-{compat}");
        }
    }
}
