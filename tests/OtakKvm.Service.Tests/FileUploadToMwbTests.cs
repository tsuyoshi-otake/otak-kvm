using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service.Tests;

/// <summary>
/// <c>uploadFile</c> all the way to a clipboard port that behaves like MWB
/// (#78): the file arrives under its own name, and nothing else counts as sent.
/// </summary>
public sealed class FileUploadToMwbTests : IDisposable
{
    // Test values only; not real security codes.
    private const string Code = "test-code-0123456789abcdef";
    private const string OtherCode = "peer-code-0123456789abcdef";

    private static readonly MachineId Self = new(0x0A0B0C0Du);

    private readonly string _dir = Directory.CreateTempSubdirectory("otak-kvm-upload-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // 16-byte cipher blocks: whole, partial and no payload blocks.
    public static TheoryData<MwbCompat, int> SchemesAndLengths()
    {
        var data = new TheoryData<MwbCompat, int>();
        foreach (var compat in Enum.GetValues<MwbCompat>())
        {
            foreach (var length in new[] { 0, 1, 4096, 300_001 })
            {
                data.Add(compat, length);
            }
        }

        return data;
    }

    public static TheoryData<MwbCompat, string, int> SchemesAndRefusals()
    {
        var data = new TheoryData<MwbCompat, string, int>();
        foreach (var compat in Enum.GetValues<MwbCompat>())
        {
            foreach (var behaviour in new[] { MwbFileReceiver.Behaviour.Refuse, MwbFileReceiver.Behaviour.CutOff })
            {
                data.Add(compat, behaviour.ToString(), 1);
                data.Add(compat, behaviour.ToString(), 300_001);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SchemesAndLengths))]
    public async Task File_ArrivesWithItsNameAndContent(MwbCompat compat, int length)
    {
        await using var mwb = new MwbFileReceiver(Code);
        var content = new byte[length];
        new Random(length).NextBytes(content);

        (await UploadAsync(mwb, Options(compat), "report 報告.txt", content)).ShouldBeTrue();

        var (name, received) = mwb.Saved.ShouldHaveSingleItem();
        name.ShouldBe("report 報告.txt");
        received.AsSpan().SequenceEqual(content).ShouldBeTrue();
        mwb.LastCompat.ShouldBe(compat);
        mwb.LastPostAction.ShouldBe(1u);
    }

    // MWB takes a label that starts like this for clipboard content.
    [Theory]
    [InlineData("image.png")]
    [InlineData("Text notes.txt")]
    public async Task NameThatLooksLikeClipboardContent_IsStillAFile(string name)
    {
        await using var mwb = new MwbFileReceiver(Code);

        (await UploadAsync(mwb, Options(MwbCompat.PowerToysSalted), name, [1, 2, 3])).ShouldBeTrue();

        mwb.Saved.ShouldHaveSingleItem().Name.ShouldBe(name);
    }

    [Theory]
    [MemberData(nameof(SchemesAndRefusals))]
    public async Task FileThatIsNotTaken_IsNotReportedAsSent(MwbCompat compat, string behaviour, int length)
    {
        await using var mwb = new MwbFileReceiver(Code, Enum.Parse<MwbFileReceiver.Behaviour>(behaviour));

        (await Should.ThrowAsync<FileUploadException>(() => UploadAsync(mwb, Options(compat), "a.bin", new byte[length])))
            .Message.ShouldBe(FileUploadFailure.NotReceived);
        mwb.Saved.ShouldBeEmpty();
    }

    // The scheme and the code come from the session, whatever is configured.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectedPeer_GetsTheFile_AsItsSessionSpeaks(bool weDialled)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mwb = new MwbFileReceiver(OtherCode);
        var ours = new LegacyPeerContext(
            Self, "this-pc", OtherCode, new SystemClock(), MwbCompat.PowerToysSalted, RemoteClipboardPort: mwb.Port);
        var theirs = new LegacyPeerContext(new MachineId(0xBBBB2222u), "MWB", OtherCode, new SystemClock(), MwbCompat.PowerToysSalted);
        await using var server = new LegacyTcpServer(weDialled ? theirs : ours, new IPEndPoint(IPAddress.Loopback, 0), NullLogger.Instance);
        server.Start();
        await using var dialled = await LegacyPeer.ConnectAsync("127.0.0.1", server.LocalEndPoint.Port, weDialled ? ours : theirs, NullLogger.Instance, ct);
        await using var accepted = await server.AcceptedPeers.ReadAsync(ct);
        var options = new OtakKvmOptions { LegacySecurityCode = Code, LegacyCompat = MwbCompat.Garage, LegacyClipboardPort = 1 };

        (await UploadAsync(mwb, options, "a.txt", [7], weDialled ? dialled : accepted, usePort: false)).ShouldBeTrue();

        mwb.Saved.ShouldHaveSingleItem().Content.ShouldBe([7]);
        mwb.LastCompat.ShouldBe(MwbCompat.PowerToysSalted);
    }

    [Fact]
    public async Task ClosedPort_IsUnreachable()
    {
        await using var mwb = new MwbFileReceiver(Code);

        (await Should.ThrowAsync<FileUploadException>(
            () => UploadAsync(mwb, Options(MwbCompat.Garage), "a.bin", [1], port: 1)))
            .Message.ShouldBe(FileUploadFailure.Unreachable);
    }

    [Fact]
    public async Task PeerWithItsOwnCode_GetsTheFile_WithoutASharedCode()
    {
        await using var mwb = new MwbFileReceiver(OtherCode);
        var options = new OtakKvmOptions
        {
            OutboundLegacyPeers =
            [
                new LegacyOutboundPeer { Host = "127.0.0.1", SecurityCode = OtherCode, Compat = MwbCompat.PowerToysSalted },
            ],
        };

        (await UploadAsync(mwb, options, "a.txt", [7])).ShouldBeTrue();

        mwb.Saved.ShouldHaveSingleItem().Content.ShouldBe([7]);
    }

    private static OtakKvmOptions Options(MwbCompat compat) => new()
    {
        LegacySecurityCode = Code,
        LegacyCompat = compat,
        OutboundLegacyPeers = [new LegacyOutboundPeer { Host = "127.0.0.1" }],
    };

    private async Task<bool> UploadAsync(
        MwbFileReceiver mwb, OtakKvmOptions options, string name, byte[] content, IPeer? live = null, bool usePort = true, int? port = null)
    {
        var path = Path.Combine(_dir, name);
        await File.WriteAllBytesAsync(path, content, TestContext.Current.CancellationToken);
        var handler = new FileUploadHandler(options, () => live is null ? [] : [live], Self, "this-pc", NullLogger.Instance);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var request = usePort
            ? JsonSerializer.SerializeToElement(new { host = "127.0.0.1", path, port = port ?? mwb.Port })
            : JsonSerializer.SerializeToElement(new { host = "127.0.0.1", path });
        return await handler.HandleAsync(request, RpcCallContext.ForCurrentProcess, deadline.Token);
    }
}
