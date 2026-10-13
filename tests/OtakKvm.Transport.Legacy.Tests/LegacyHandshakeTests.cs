using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyHandshakeTests
{
    private const string Code = "1234567890ABCDEF";

    [Fact]
    public async Task ClientServer_SameSecurityCode_SucceedsAndExchangesIdentity()
    {
        // Two paired streams — A writes → B reads and vice versa.
        var aToB = new DuplexStream();
        var bToA = new DuplexStream();

        using var senderCipher = MwbCipher.FromSecurityCode(Code);
        using var receiverCipher = MwbCipher.FromSecurityCode(Code);
        var magic = MwbMagicNumber.Compute(Code);

        var aWriter = new LegacyFrameWriter(senderCipher.CreateEncryptingStream(aToB), magic);
        var aReader = new LegacyFrameReader(senderCipher.CreateDecryptingStream(bToA), magic);
        var bWriter = new LegacyFrameWriter(receiverCipher.CreateEncryptingStream(bToA), magic);
        var bReader = new LegacyFrameReader(receiverCipher.CreateDecryptingStream(aToB), magic);

        var aSelf = new MachineId(0xAAAA1111);
        var bSelf = new MachineId(0xBBBB2222);

        var clientTask = LegacyHandshake.PerformClientAsync(aReader, aWriter, aSelf, "HOST-A");
        var serverTask = LegacyHandshake.PerformServerAsync(bReader, bWriter, bSelf, "HOST-B");

        var serverResult = await serverTask;
        var clientResult = await clientTask;

        clientResult.Outcome.ShouldBe(HandshakeOutcome.Ok);
        clientResult.RemoteId.ShouldBe(bSelf);
        clientResult.RemoteName.ShouldBe("HOST-B");

        serverResult.Outcome.ShouldBe(HandshakeOutcome.Ok);
        serverResult.RemoteId.ShouldBe(aSelf);
        serverResult.RemoteName.ShouldBe("HOST-A");
    }

    [Fact]
    public async Task ClientServer_DifferentSecurityCode_ClientGetsTooManyInvalid()
    {
        var aToB = new DuplexStream();
        var bToA = new DuplexStream();

        using var senderCipher = MwbCipher.FromSecurityCode(Code);
        using var receiverCipher = MwbCipher.FromSecurityCode("WRONG-CODE-1234567890");
        var senderMagic = MwbMagicNumber.Compute(Code);
        var receiverMagic = MwbMagicNumber.Compute("WRONG-CODE-1234567890");

        var aWriter = new LegacyFrameWriter(senderCipher.CreateEncryptingStream(aToB), senderMagic);
        var aReader = new LegacyFrameReader(senderCipher.CreateDecryptingStream(bToA), senderMagic);
        var bWriter = new LegacyFrameWriter(receiverCipher.CreateEncryptingStream(bToA), receiverMagic);
        var bReader = new LegacyFrameReader(receiverCipher.CreateDecryptingStream(aToB), receiverMagic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var clientTask = LegacyHandshake.PerformClientAsync(
            aReader, aWriter, new MachineId(1), "HOST-A", cts.Token);
        var serverTask = LegacyHandshake.PerformServerAsync(
            bReader, bWriter, new MachineId(2), "HOST-B", cts.Token);

        // Server side should hit too many invalid packets (decrypted garbage).
        var serverResult = await serverTask;
        serverResult.Outcome.ShouldBe(HandshakeOutcome.TooManyInvalidPackets);

        // Client will never see a response; we don't wait indefinitely.
        await cts.CancelAsync();
        var clientResult = await clientTask;
        clientResult.Outcome.ShouldBeOneOf(
            HandshakeOutcome.TooManyInvalidPackets,
            HandshakeOutcome.Cancelled,
            HandshakeOutcome.PeerClosed);
    }

    [Theory]
    [InlineData(0xAAAA1111u)]
    [InlineData(0u)] // only the nonces give it away
    public async Task AnEndpointThatEchoesThisHostsBytes_IsReflected(uint selfId)
    {
        // Both directions are keyed by the same code, so this host's own
        // packets decrypt fine when they come back (#33).
        var loop = new DuplexStream();
        using var encrypting = MwbCipher.FromSecurityCode(Code);
        using var decrypting = MwbCipher.FromSecurityCode(Code);
        var magic = MwbMagicNumber.Compute(Code);
        var writer = new LegacyFrameWriter(encrypting.CreateEncryptingStream(loop), magic);
        var reader = new LegacyFrameReader(decrypting.CreateDecryptingStream(loop), magic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var result = await LegacyHandshake.PerformClientAsync(
            reader, writer, new MachineId(selfId), "HOST-A", cts.Token);

        result.Outcome.ShouldBe(HandshakeOutcome.Reflected);
        result.RemoteId.ShouldBe(default);
        result.RemoteName.ShouldBeNull();
    }

    [Fact]
    public async Task APeerWithThisHostsMachineId_IsReflected_OnBothSides()
    {
        var (a, b) = Pair();
        var self = new MachineId(0xAAAA1111);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, self, "HOST-A", cts.Token);
        var server = LegacyHandshake.PerformServerAsync(b.Reader, b.Writer, self, "HOST-B", cts.Token);

        (await client).Outcome.ShouldBe(HandshakeOutcome.Reflected);
        (await server).Outcome.ShouldBe(HandshakeOutcome.Reflected);
    }

    [Fact]
    public async Task AHandshakeCarryingThisHostsMachineId_IsReflected_WithoutWaitingForAnAck()
    {
        var (a, b) = Pair();
        var self = new MachineId(0xAAAA1111);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, self, "HOST-A", cts.Token);

        // A Handshake of its own under this host's id, with other nonces;
        // no Ack follows.
        var handshake = new LegacyDATA
        {
            Type = LegacyPackageType.Handshake,
            Src = self.Value,
            Machine1 = 1,
            Machine2 = 2,
            Machine3 = 3,
            Machine4 = 4,
        };
        await b.Writer.WriteAsync(handshake, cts.Token);
        await b.Writer.FlushAsync(cts.Token);

        var result = await client;
        result.Outcome.ShouldBe(HandshakeOutcome.Reflected);
        result.RemoteId.ShouldBe(default);
    }

    [Fact]
    public async Task AnAckAlone_CarryingThisHostsMachineId_IsReflected()
    {
        var (a, b) = Pair();
        var self = new MachineId(0xAAAA1111);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, self, "HOST-A", cts.Token);

        // Answers the first Handshake with a correct Ack only, under this
        // host's own id.
        var handshake = await b.Reader.ReadAsync(cts.Token);
        handshake.Outcome.ShouldBe(FrameReadOutcome.Valid);
        var ack = new LegacyDATA
        {
            Type = LegacyPackageType.HandshakeAck,
            Src = self.Value,
            Machine1 = ~handshake.Packet.Machine1,
            Machine2 = ~handshake.Packet.Machine2,
            Machine3 = ~handshake.Packet.Machine3,
            Machine4 = ~handshake.Packet.Machine4,
        };
        await b.Writer.WriteAsync(ack, cts.Token);
        await b.Writer.FlushAsync(cts.Token);

        (await client).Outcome.ShouldBe(HandshakeOutcome.Reflected);
    }

    [Fact]
    public async Task AnAckAlone_CarryingAnotherMachineId_IsOk()
    {
        var (a, b) = Pair();
        var peer = new MachineId(0xBBBB2222);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, new MachineId(0xAAAA1111), "HOST-A", cts.Token);

        var handshake = await b.Reader.ReadAsync(cts.Token);
        var ack = new LegacyDATA
        {
            Type = LegacyPackageType.HandshakeAck,
            Src = peer.Value,
            Machine1 = ~handshake.Packet.Machine1,
            Machine2 = ~handshake.Packet.Machine2,
            Machine3 = ~handshake.Packet.Machine3,
            Machine4 = ~handshake.Packet.Machine4,
        };
        ack.WriteMachineName("HOST-B");
        await b.Writer.WriteAsync(ack, cts.Token);
        await b.Writer.FlushAsync(cts.Token);

        var result = await client;
        result.Outcome.ShouldBe(HandshakeOutcome.Ok);
        result.RemoteId.ShouldBe(peer);
        result.RemoteName.ShouldBe("HOST-B");
    }

    [Fact]
    public async Task AnMwbPeer_IsKnownByTheSrcOfItsAck_NotTheRandomSrcOfItsHandshake()
    {
        // MWB fills its Handshake with random bytes, Src included, and only
        // its Ack carries the real machine id: TcpSend replaces the Ack's
        // Src = ID.NONE with Common.MachineID (#46).
        var (a, b) = Pair();
        var real = new MachineId(0xCCCC3333);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, new MachineId(0xAAAA1111), "HOST-A", cts.Token);

        await SendMwbHandshakeAsync(b.Writer, randomSrc: 0x5EED0001, cts.Token);
        var ours = await b.Reader.ReadAsync(cts.Token);
        await SendAckAsync(b.Writer, ours.Packet, real.Value, "MWB-PEER", cts.Token);

        var result = await client;
        result.Outcome.ShouldBe(HandshakeOutcome.Ok);
        result.RemoteId.ShouldBe(real);
        result.RemoteName.ShouldBe("MWB-PEER");
    }

    [Fact]
    public async Task ThisHostsAck_CarriesItsOwnMachineId_LikeMwbsAckDoes()
    {
        // MWB records the Src of the peer's Ack as that socket's machine id
        // and sends targeted packets only to sockets with the target's id
        // (#46); an Ack with Src 0 left this host unreachable for them.
        var (a, b) = Pair();
        var self = new MachineId(0xAAAA1111);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, self, "HOST-A", cts.Token);

        await SendMwbHandshakeAsync(b.Writer, randomSrc: 0x5EED0002, cts.Token);
        FrameReadResult frame;
        do
        {
            frame = await b.Reader.ReadAsync(cts.Token);
        }
        while (frame.Packet.Type == LegacyPackageType.Handshake);

        frame.Packet.Type.ShouldBe(LegacyPackageType.HandshakeAck);
        frame.Packet.Src.ShouldBe(self.Value);
        frame.Packet.Des.ShouldBe(0x5EED0002u);
        frame.Packet.ReadMachineName().ShouldBe("HOST-A");

        await cts.CancelAsync();
        (await client).Outcome.ShouldBe(HandshakeOutcome.Cancelled);
    }

    [Fact]
    public async Task AnAckWithoutSrcOrName_FallsBackToTheHandshake()
    {
        // otak-kvm up to 0.1.7 answered with Src 0; its Handshake carried
        // its real id.
        var (a, b) = Pair();
        var peer = new MachineId(0xBBBB2222);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = LegacyHandshake.PerformClientAsync(a.Reader, a.Writer, new MachineId(0xAAAA1111), "HOST-A", cts.Token);

        var handshake = new LegacyDATA { Type = LegacyPackageType.Handshake, Src = peer.Value, Machine1 = 1, Machine2 = 2, Machine3 = 3, Machine4 = 4 };
        handshake.WriteMachineName("OLD-OTAK");
        await b.Writer.WriteAsync(handshake, cts.Token);
        var ours = await b.Reader.ReadAsync(cts.Token);
        await SendAckAsync(b.Writer, ours.Packet, src: 0, name: null, cts.Token);

        var result = await client;
        result.Outcome.ShouldBe(HandshakeOutcome.Ok);
        result.RemoteId.ShouldBe(peer);
        result.RemoteName.ShouldBe("OLD-OTAK");
    }

    // A Handshake the way MWB builds one: random bytes, then Type and MachineName.
    private static async Task SendMwbHandshakeAsync(LegacyFrameWriter writer, uint randomSrc, CancellationToken ct)
    {
        var handshake = new LegacyDATA
        {
            Type = LegacyPackageType.Handshake,
            Id = 0x1D1D1D1D,
            Src = randomSrc,
            Des = 0xDE5DE5DE,
            Machine1 = 0x11111111,
            Machine2 = 0x22222222,
            Machine3 = 0x33333333,
            Machine4 = 0x44444444,
        };
        handshake.WriteMachineName("MWB-PEER");
        await writer.WriteAsync(handshake, ct);
        await writer.FlushAsync(ct);
    }

    private static async Task SendAckAsync(LegacyFrameWriter writer, LegacyDATA answered, uint src, string? name, CancellationToken ct)
    {
        answered.Type.ShouldBe(LegacyPackageType.Handshake);
        var ack = new LegacyDATA
        {
            Type = LegacyPackageType.HandshakeAck,
            Src = src,
            Des = answered.Src,
            Machine1 = ~answered.Machine1,
            Machine2 = ~answered.Machine2,
            Machine3 = ~answered.Machine3,
            Machine4 = ~answered.Machine4,
        };
        if (name is not null)
        {
            ack.WriteMachineName(name);
        }

        await writer.WriteAsync(ack, ct);
        await writer.FlushAsync(ct);
    }

    // Two endpoints joined by a pipe each way, keyed by the same code.
    private static ((LegacyFrameReader Reader, LegacyFrameWriter Writer) A,
        (LegacyFrameReader Reader, LegacyFrameWriter Writer) B) Pair()
    {
        var aToB = new DuplexStream();
        var bToA = new DuplexStream();
        var magic = MwbMagicNumber.Compute(Code);
        var a = (
            new LegacyFrameReader(MwbCipher.FromSecurityCode(Code).CreateDecryptingStream(bToA), magic),
            new LegacyFrameWriter(MwbCipher.FromSecurityCode(Code).CreateEncryptingStream(aToB), magic));
        var b = (
            new LegacyFrameReader(MwbCipher.FromSecurityCode(Code).CreateDecryptingStream(aToB), magic),
            new LegacyFrameWriter(MwbCipher.FromSecurityCode(Code).CreateEncryptingStream(bToA), magic));
        return (a, b);
    }

    /// <summary>
    /// MemoryStream-backed pipe where writes land at the end and reads
    /// advance a separate cursor — mimics a one-direction TCP flow.
    /// </summary>
    private sealed class DuplexStream : Stream
    {
        private readonly MemoryStream _buffer = new();
        private readonly SemaphoreSlim _available = new(0);
        private readonly object _lock = new();
        private long _readCursor;
        private bool _closed;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length
        {
            get
            {
                lock (_lock) { return _buffer.Length - _readCursor; }
            }
        }

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                _buffer.Position = _buffer.Length;
                _buffer.Write(buffer, offset, count);
            }

            // Release as many permits as bytes so readers don't starve.
            _available.Release(count);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                lock (_lock)
                {
                    var available = (int)(_buffer.Length - _readCursor);
                    if (available > 0)
                    {
                        var take = Math.Min(available, count);
                        _buffer.Position = _readCursor;
                        _buffer.Read(buffer, offset, take);
                        _readCursor += take;
                        // Consume one permit per byte taken.
                        for (var i = 0; i < take; i++)
                        {
                            _available.Wait(0);
                        }

                        return take;
                    }

                    if (_closed)
                    {
                        return 0;
                    }
                }

                _available.Wait();
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (true)
            {
                lock (_lock)
                {
                    var available = (int)(_buffer.Length - _readCursor);
                    if (available > 0)
                    {
                        var take = Math.Min(available, buffer.Length);
                        _buffer.Position = _readCursor;
                        _buffer.Read(buffer.Span[..take]);
                        _readCursor += take;
                        for (var i = 0; i < take; i++)
                        {
                            _available.Wait(0);
                        }

                        return take;
                    }

                    if (_closed)
                    {
                        return 0;
                    }
                }

                await _available.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closed = true;
                _available.Release();
                _buffer.Dispose();
                _available.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
