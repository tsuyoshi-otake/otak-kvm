using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The record layer of PowerToys 0.103 connections. Most tests connect two of
/// our own ends through memory, with hellos made up here; the recorded session
/// pins them to PowerToys' bytes.
/// </summary>
public sealed class MwbAuthenticatedStreamTests
{
    // Test values only; not a real security code.
    private const string Code = "record-layer-code-0123";
    private const byte Control = 0;
    private const byte Clipboard = 1;
    private const int RecordOverhead = 2 + 16;
    private const int MaxPayload = 16384;

    // One clipboard connection between two ends of PowerToys 0.103.3551's own
    // AuthenticatedStream.cs, recorded on 2026-12-23. The dialler wrote "from
    // the client", "and more" and its end; the listener "from the server" and
    // its end.
    private const string RecordedCode = "otak-kvm-103-vector-0001";

    private static readonly byte[] RecordedClient = Convert.FromHexString(
        "4D574201010137FB2055A78AE56816BF8FA4D71A3F932097C83D8AB8D23A5D287EA471DB8733"
        + "0000664A611EBF792F98F395E8372B129845"
        + "000F98C2C9A9A902BA93A152D9C961429DEDEE487A34D5EB72520F13412FDB7D55"
        + "0008E2999F82428B48B3A3B034E14D31CF8F7CB6E0355DFC2C6A"
        + "00003881F6F447DE830B85302939299C5808");

    private static readonly byte[] RecordedServer = Convert.FromHexString(
        "4D5742010100E4A6465FA3DE1B214FDB2A1A60906E5A257F3DFB6E9B48B4146E2A65B4E528B8"
        + "0000C377886D037EE09033B56DEE1418B830"
        + "000FA696487A303832BE98D2FB6DB307C03107A2C1BF0E9B079A69CEA2B0DDDBD1"
        + "0000307F19E608478558C486CA6075B7638E");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<int> ReadAsync(Stream stream, byte[] buffer) => await stream.ReadAsync(buffer, Ct);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordedPowerToysSession_IsReproducedByteForByte(bool asClient)
    {
        var (ours, theirs) = asClient ? (RecordedClient, RecordedServer) : (RecordedServer, RecordedClient);
        const int hello = MwbAuthenticatedStream.HelloSize;
        var wire = new Duplex(theirs[hello..]);
        await using var stream = await MwbAuthenticatedStream.ConfirmAsync(
            MwbAuthenticatedStream.FromHellos(
                wire, RecordedCode, RecordedClient.AsSpan(0, hello), RecordedServer.AsSpan(0, hello), asClient),
            Ct);

        foreach (var text in asClient ? ["from the client", "and more"] : new[] { "from the server" })
        {
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(text), Ct);
        }

        await stream.CompleteWritingAsync(Ct);
        var read = new MemoryStream();
        await stream.CopyToAsync(read, Ct);

        Convert.ToHexString(wire.Written).ShouldBe(Convert.ToHexString(ours[hello..]));
        System.Text.Encoding.ASCII.GetString(read.ToArray()).ShouldBe(asClient ? "from the server" : "from the clientand more");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(MaxPayload)]
    [InlineData(MaxPayload + 1)]
    [InlineData(100_000)]
    public async Task Data_RoundTrips_InRecordsOfAtMost16KiB(int length)
    {
        var data = RandomNumberGenerator.GetBytes(length);
        var pair = new Pair();

        await pair.Client.WriteAsync(data, Ct);
        await pair.Client.CompleteWritingAsync(Ct);

        var records = (length + MaxPayload - 1) / MaxPayload;
        pair.Wire.Written.Length.ShouldBe(length + (records + 1) * RecordOverhead);
        var received = new MemoryStream();
        await pair.ServerReading(pair.Wire.Written).CopyToAsync(received, Ct);
        received.ToArray().AsSpan().SequenceEqual(data).ShouldBeTrue();
    }

    [Fact]
    public async Task EmptyWrite_SendsNothing_SoItCannotLookLikeTheEnd()
    {
        var pair = new Pair();

        await pair.Client.WriteAsync(ReadOnlyMemory<byte>.Empty, Ct);

        pair.Wire.Written.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(1, 1)] // length 5 -> 4
    [InlineData(2, 0x80)] // first byte of the ciphertext
    [InlineData(6, 1)] // last byte of the ciphertext
    [InlineData(7, 1)] // first byte of the tag
    [InlineData(22, 0x80)] // last byte of the tag
    public async Task ChangedRecord_IsRefused_AndNothingIsReadAfterIt(int at, byte bits)
    {
        var pair = new Pair();
        await pair.Client.WriteAsync("hello"u8.ToArray(), Ct);
        await pair.Client.WriteAsync("world"u8.ToArray(), Ct);
        var wire = pair.Wire.Written;
        wire[at] ^= bits;
        var server = pair.ServerReading(wire);
        var buffer = new byte[16];

        await Should.ThrowAsync<AuthenticationTagMismatchException>(() => ReadAsync(server, buffer));

        buffer.ShouldAllBe(b => b == 0);
        await Should.ThrowAsync<IOException>(() => ReadAsync(server, buffer));
    }

    [Theory]
    [InlineData(1, 0)] // swapped
    [InlineData(0, 0)] // repeated
    [InlineData(1, 1)] // the first one missing
    public async Task RecordOutOfTurn_IsRefused(int first, int second)
    {
        var pair = new Pair();
        byte[][] records = [await pair.SealAsync("one"u8.ToArray()), await pair.SealAsync("two"u8.ToArray())];
        var server = pair.ServerReading([.. records[first], .. records[second]]);

        await Should.ThrowAsync<AuthenticationTagMismatchException>(async () =>
        {
            await server.ReadExactlyAsync(new byte[3], Ct);
            await server.ReadExactlyAsync(new byte[3], Ct);
        });
    }

    [Fact]
    public async Task OwnRecord_SentBack_IsRefused()
    {
        var pair = new Pair();
        var record = await pair.SealAsync("echo"u8.ToArray());

        await using var client = pair.End(record, Code, isClient: true);

        await Should.ThrowAsync<AuthenticationTagMismatchException>(() => ReadAsync(client, new byte[8]));
    }

    [Fact]
    public async Task RecordOver16KiB_IsRefusedByItsLength()
    {
        var header = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(header, MaxPayload + 1);

        // Nothing follows the length: a reader that waited for the rest would
        // report the end of the connection instead.
        await Should.ThrowAsync<InvalidDataException>(
            () => ReadAsync(new Pair().ServerReading(header), new byte[8]));
    }

    [Fact]
    public async Task ConnectionThatClosesWithoutTheEnd_IsNotTheEndOfTheData()
    {
        var pair = new Pair();
        await pair.Client.WriteAsync("half"u8.ToArray(), Ct);
        var server = pair.ServerReading(pair.Wire.Written);
        await server.ReadExactlyAsync(new byte[4], Ct);

        await Should.ThrowAsync<EndOfStreamException>(() => ReadAsync(server, new byte[4]));
    }

    [Fact]
    public async Task AfterTheEnd_ReadsStayAtZero_AndNothingMoreCanBeWritten()
    {
        var pair = new Pair();
        await pair.Client.CompleteWritingAsync(Ct);
        var server = pair.ServerReading(pair.Wire.Written);

        (await ReadAsync(server, new byte[4])).ShouldBe(0);
        (await ReadAsync(server, new byte[4])).ShouldBe(0);

        var sent = pair.Wire.Written.Length;
        pair.Client.CanWrite.ShouldBeFalse();
        await Should.ThrowAsync<InvalidOperationException>(async () => await pair.Client.WriteAsync("x"u8.ToArray(), Ct));
        await Should.ThrowAsync<InvalidOperationException>(async () => await pair.Client.CompleteWritingAsync(Ct));
        pair.Wire.Written.Length.ShouldBe(sent);
    }

    [Fact]
    public async Task WriteCutOffPartWay_EndsTheDirection()
    {
        var pair = new Pair();
        pair.Wire.Block = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var write = pair.Client.WriteAsync("part"u8.ToArray(), cts.Token).AsTask();

        // A second record would be sealed over the buffer of the first.
        await Should.ThrowAsync<InvalidOperationException>(async () => await pair.Client.WriteAsync("x"u8.ToArray(), Ct));
        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await write);

        pair.Wire.Block = false;
        await Should.ThrowAsync<IOException>(async () => await pair.Client.WriteAsync("more"u8.ToArray(), Ct));
        pair.Wire.Written.ShouldBeEmpty();
    }

    [Fact]
    public async Task RecordNumbers_AreNeverUsedTwice()
    {
        var pair = new Pair();
        typeof(MwbAuthenticatedStream).GetField("_sendSequence", BindingFlags.NonPublic | BindingFlags.Instance)
            .ShouldNotBeNull().SetValue(pair.Client, uint.MaxValue - 1);
        await pair.Client.WriteAsync("last"u8.ToArray(), Ct);
        var sent = pair.Wire.Written.Length;

        await Should.ThrowAsync<IOException>(async () => await pair.Client.WriteAsync("one more"u8.ToArray(), Ct));

        pair.Wire.Written.Length.ShouldBe(sent);
    }

    // ---- setup --------------------------------------------------------------

    [Fact]
    public async Task BothEnds_WithDifferentCodes_SaySo()
    {
        await using var tcp = await TcpPair.ConnectAsync(Ct);
        var client = MwbAuthenticatedStream.OpenAsync(tcp.Client, Code, Control, Ct);
        await tcp.Server.ReadExactlyAsync(new byte[MwbAuthenticatedStream.ProtocolSize], Ct);
        var server = MwbAuthenticatedStream.AcceptAsync(tcp.Server, Code + "x", Control, Ct);

        foreach (var end in new[] { client, server })
        {
            (await Should.ThrowAsync<AuthenticationTagMismatchException>(async () => await end))
                .Message.ShouldBe("The peer has a different security code.");
        }
    }

    [Theory]
    [InlineData(Clipboard, 0)] // the other channel
    [InlineData(Control, 1)] // two diallers, or our own hello sent back
    public async Task Dialler_RefusesAHelloForAnotherChannelOrRole(byte purpose, byte role)
    {
        byte[] hello = [.. "MWB\x01"u8, purpose, role, .. new byte[32]];

        await Should.ThrowAsync<InvalidDataException>(
            () => MwbAuthenticatedStream.OpenAsync(new Duplex(hello), Code, Control, Ct));
    }

    [Theory]
    [InlineData(Clipboard, 1)]
    [InlineData(Control, 0)]
    public async Task Listener_RefusesAHelloForAnotherChannelOrRole_WithoutAnswering(byte purpose, byte role)
    {
        var wire = new Duplex([purpose, role, .. new byte[32]]);

        await Should.ThrowAsync<InvalidDataException>(() => MwbAuthenticatedStream.AcceptAsync(wire, Code, Control, Ct));

        wire.Written.ShouldBeEmpty();
    }

    // An older MWB answers in its own scheme and may send less than a hello.
    [Fact]
    public async Task Dialler_RecognisesAnOlderPeer_ByItsFirstFourBytes()
    {
        await Should.ThrowAsync<InvalidDataException>(
            () => MwbAuthenticatedStream.OpenAsync(new Duplex([1, 2, 3, 4]), Code, Control, Ct));
    }

    [Fact]
    public async Task DataBeforeTheConfirmation_IsRefused()
    {
        var pair = new Pair();
        await pair.Client.WriteAsync("early"u8.ToArray(), Ct);

        await Should.ThrowAsync<InvalidDataException>(
            () => MwbAuthenticatedStream.ConfirmAsync(pair.ServerReading(pair.Wire.Written), Ct));
    }

    /// <summary>Two ends with the same keys; the client writes to <see cref="Wire"/>.</summary>
    private sealed class Pair
    {
        private readonly byte[] _clientHello = RandomNumberGenerator.GetBytes(MwbAuthenticatedStream.HelloSize);
        private readonly byte[] _serverHello = RandomNumberGenerator.GetBytes(MwbAuthenticatedStream.HelloSize);

        public Pair() => Client = MwbAuthenticatedStream.FromHellos(Wire, Code, _clientHello, _serverHello, isClient: true);

        public Duplex Wire { get; } = new([]);

        public MwbAuthenticatedStream Client { get; }

        public MwbAuthenticatedStream ServerReading(byte[] wire) => End(wire, Code, isClient: false);

        public MwbAuthenticatedStream End(byte[] wire, string code, bool isClient) =>
            MwbAuthenticatedStream.FromHellos(new Duplex(wire), code, _clientHello, _serverHello, isClient);

        /// <summary>The client's next record.</summary>
        public async Task<byte[]> SealAsync(byte[] data)
        {
            var before = Wire.Written.Length;
            await Client.WriteAsync(data, Ct);
            return Wire.Written[before..];
        }
    }

    /// <summary>A connection whose incoming bytes are fixed and then end; keeps what is written to it.</summary>
    private sealed class Duplex(byte[] incoming) : Stream
    {
        private readonly MemoryStream _incoming = new(incoming);
        private readonly MemoryStream _written = new();

        public byte[] Written => _written.ToArray();

        /// <summary>Writes wait until they are cancelled.</summary>
        public bool Block { get; set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _incoming.ReadAsync(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Block)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await _written.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>Both ends of one loopback connection.</summary>
internal sealed class TcpPair(TcpClient client, TcpClient server) : IAsyncDisposable
{
    public NetworkStream Client => client.GetStream();

    public NetworkStream Server => server.GetStream();

    public static async Task<TcpPair> ConnectAsync(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        return new TcpPair(client, await listener.AcceptTcpClientAsync(ct));
    }

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        server.Dispose();
        return ValueTask.CompletedTask;
    }
}
