using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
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
