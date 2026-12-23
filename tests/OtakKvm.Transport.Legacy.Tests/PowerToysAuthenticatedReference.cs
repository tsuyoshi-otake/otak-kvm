using System.Buffers.Binary;
using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// Independent re-implementation of one end of a PowerToys Mouse Without
/// Borders 0.103 connection, written from <c>App/Core/AuthenticatedStream.cs</c>.
/// Like <see cref="PowerToysSaltedReference"/> it uses only BCL crypto and none
/// of the production helpers, so a deviation on our side fails instead of being
/// mirrored. Records can also be sealed without being sent, for a peer that
/// sends them wrongly.
/// </summary>
internal sealed class PowerToysAuthenticatedReference : Stream
{
    public const int HelloSize = 38;

    private readonly Stream _network;
    private readonly AesGcm _writer;
    private readonly AesGcm _reader;
    private uint _sent;
    private uint _received;
    private byte[] _unread = [];
    private bool _peerComplete;

    private PowerToysAuthenticatedReference(Stream network, byte[] keys, bool isClient)
    {
        _network = network;
        _writer = new AesGcm(keys.AsSpan(isClient ? 0 : 32, 32), 16);
        _reader = new AesGcm(keys.AsSpan(isClient ? 32 : 0, 32), 16);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>"MWB", version 1, the channel, the role, 32 random bytes.</summary>
    public static byte[] Hello(bool isClient, bool isClipboard) =>
        [(byte)'M', (byte)'W', (byte)'B', 1, (byte)(isClipboard ? 1 : 0), (byte)(isClient ? 1 : 0), .. RandomNumberGenerator.GetBytes(32)];

    /// <summary><c>AuthenticatedStream.Open</c>: hellos, keys, and one empty record each way.</summary>
    public static async Task<PowerToysAuthenticatedReference> OpenAsync(
        Stream network, string securityCode, bool isClient, bool isClipboard, CancellationToken ct)
    {
        var local = Hello(isClient, isClipboard);
        await network.WriteAsync(local, ct);
        var remote = new byte[HelloSize];
        await network.ReadExactlyAsync(remote, ct);
        if (!remote.AsSpan(0, 5).SequenceEqual(local.AsSpan(0, 5)) || remote[5] != (isClient ? 0 : 1))
        {
            throw new InvalidDataException("The hello is not the one a 0.103 peer sends here.");
        }

        byte[] transcript = isClient ? [.. local, .. remote] : [.. remote, .. local];
        var keys = Rfc2898DeriveBytes.Pbkdf2(securityCode, transcript, 100_000, HashAlgorithmName.SHA512, 64);
        var endpoint = new PowerToysAuthenticatedReference(network, keys, isClient);
        await endpoint.WriteRecordAsync([], ct);
        if ((await endpoint.ReadRecordAsync(ct)).Length != 0)
        {
            throw new InvalidDataException("Expected connection confirmation.");
        }

        return endpoint;
    }

    /// <summary>The next record as it goes over the wire, counted as sent.</summary>
    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        var record = new byte[2 + plaintext.Length + 16];
        BinaryPrimitives.WriteUInt16BigEndian(record, (ushort)plaintext.Length);
        _writer.Encrypt(
            Nonce(_sent++), plaintext, record.AsSpan(2, plaintext.Length), record.AsSpan(2 + plaintext.Length), record.AsSpan(0, 2));
        return record;
    }

    public async Task WriteRecordAsync(byte[] plaintext, CancellationToken ct) =>
        await _network.WriteAsync(Seal(plaintext), ct);

    /// <summary><c>CompleteWriting</c>.</summary>
    public Task CompleteWritingAsync(CancellationToken ct) => WriteRecordAsync([], ct);

    public async Task<byte[]> ReadRecordAsync(CancellationToken ct)
    {
        var header = new byte[2];
        await _network.ReadExactlyAsync(header, ct);
        var length = BinaryPrimitives.ReadUInt16BigEndian(header);
        length.ShouldBeLessThanOrEqualTo((ushort)16384);
        var sealedBytes = new byte[length + 16];
        await _network.ReadExactlyAsync(sealedBytes, ct);
        var plaintext = new byte[length];
        _reader.Decrypt(Nonce(_received++), sealedBytes.AsSpan(0, length), sealedBytes.AsSpan(length), plaintext, header);
        return plaintext;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_unread.Length == 0 && !_peerComplete)
        {
            _unread = await ReadRecordAsync(cancellationToken);
            _peerComplete = _unread.Length == 0;
        }

        var count = Math.Min(buffer.Length, _unread.Length);
        _unread.AsSpan(0, count).CopyTo(buffer.Span);
        _unread = _unread[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        for (var at = 0; at < buffer.Length; at += 16384)
        {
            await WriteRecordAsync(buffer[at..Math.Min(buffer.Length, at + 16384)].ToArray(), cancellationToken);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _writer.Dispose();
            _reader.Dispose();
        }

        base.Dispose(disposing);
    }

    private static byte[] Nonce(uint sequence)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), sequence);
        return nonce;
    }
}
