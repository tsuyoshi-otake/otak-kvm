namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Read-only stream that first returns bytes already taken off the socket,
/// then continues reading from the socket. Lets inbound scheme detection
/// look at a peer's first ciphertext bytes and still hand the untouched
/// byte sequence to the decrypting <see cref="System.Security.Cryptography.CryptoStream"/>.
/// </summary>
/// <remarks>
/// Does not own <c>inner</c>: disposing this stream leaves the socket open,
/// matching the <c>leaveOpen: true</c> CryptoStreams layered over it.
/// </remarks>
internal sealed class PrefixReplayStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _prefix;
    private int _prefixOffset;

    public PrefixReplayStream(ReadOnlySpan<byte> prefix, Stream inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _prefix = prefix.ToArray();
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (TryReadPrefix(buffer, out var n))
        {
            return n;
        }

        return _inner.Read(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (TryReadPrefix(buffer.Span, out var n))
        {
            return ValueTask.FromResult(n);
        }

        return _inner.ReadAsync(buffer, cancellationToken);
    }

    private bool TryReadPrefix(Span<byte> buffer, out int read)
    {
        var remaining = _prefix.Length - _prefixOffset;
        if (remaining <= 0 || buffer.IsEmpty)
        {
            read = 0;
            return remaining > 0;
        }

        read = Math.Min(remaining, buffer.Length);
        _prefix.AsSpan(_prefixOffset, read).CopyTo(buffer);
        _prefixOffset += read;
        return true;
    }

    public override void Flush()
    {
        // Read-only: nothing buffered for writing.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
