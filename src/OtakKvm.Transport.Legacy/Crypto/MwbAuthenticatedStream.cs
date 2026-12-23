using System.Buffers.Binary;
using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Both directions of one <see cref="MwbCompat.PowerToysAuthenticated"/>
/// connection: PowerToys 0.103's <c>AuthenticatedStream</c>, written from its
/// wire format (docs/PROTOCOL-LEGACY.md §7.5).
/// </summary>
/// <remarks>
/// <para>
/// Each side sends a cleartext hello and derives two keys, one per direction,
/// from the security code and both hellos. After that everything travels in
/// records: a 2-byte length, AES-256-GCM ciphertext, a 16-byte tag. The nonce
/// is the record's number in its direction, so a changed, repeated, missing or
/// reordered record fails to authenticate.
/// </para>
/// <para>
/// An empty record ends the peer's writing: only then does a read return 0.
/// A connection that closes without one throws
/// <see cref="EndOfStreamException"/>, so a cut transfer never looks complete.
/// </para>
/// <para>
/// One read and one write may run at a time. A read or write that fails or is
/// cancelled part-way ends that direction for good: bytes of a record are
/// already consumed or sent. Does not own the network stream.
/// </para>
/// </remarks>
internal sealed class MwbAuthenticatedStream : Stream
{
    /// <summary>Protocol, purpose, role, then the random challenge.</summary>
    internal const int HelloSize = ProtocolSize + 2 + ChallengeSize;

    /// <summary>Bytes of a hello that identify the scheme.</summary>
    internal const int ProtocolSize = 4;

    internal const int MaxPayload = 16 * 1024;

    private const int ChallengeSize = 32;
    private const int KeySize = 32;
    private const int KeyDerivationIterations = 100_000;
    private const int LengthSize = sizeof(ushort);
    private const int TagSize = 16;
    private const int NonceSize = 12;
    private const int MaxRecord = LengthSize + MaxPayload + TagSize;
    private const byte ClientRole = 1;
    private const byte ServerRole = 0;

    private readonly Stream _network;
    private readonly AesGcm _sealer;
    private readonly AesGcm _opener;
    private readonly byte[] _sendBuffer = new byte[MaxRecord];
    private readonly byte[] _receiveBuffer = new byte[MaxRecord];
    private readonly byte[] _plaintext = new byte[MaxPayload];
    private uint _sendSequence;
    private uint _receiveSequence;
    private int _plaintextOffset;
    private int _plaintextLength;
    private int _writing;
    private bool _writingComplete;
    private bool _peerComplete;
    private bool _sendFaulted;
    private bool _receiveFaulted;
    private bool _disposed;

    private MwbAuthenticatedStream(Stream network, ReadOnlySpan<byte> sendKey, ReadOnlySpan<byte> receiveKey)
    {
        _network = network;
        _sealer = new AesGcm(sendKey, TagSize);
        _opener = new AesGcm(receiveKey, TagSize);
    }

    private static ReadOnlySpan<byte> Protocol => "MWB\x01"u8;

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => !_disposed && !_writingComplete;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>
    /// True when a connection opening with these <see cref="ProtocolSize"/>
    /// bytes speaks this scheme. An older one starts with random bytes, so it
    /// is taken for this scheme once in 2^32 connections.
    /// </summary>
    internal static bool IsHello(ReadOnlySpan<byte> firstBytes) => firstBytes.StartsWith(Protocol);

    /// <summary>
    /// Set up the dialling side: exchange hellos, then prove the security code
    /// to each other. Waits for the peer, so the caller bounds the time.
    /// </summary>
    /// <exception cref="InvalidDataException">The peer speaks an older scheme,
    /// or answered for another channel or role.</exception>
    /// <exception cref="AuthenticationTagMismatchException">The peer has a different security code.</exception>
    /// <exception cref="EndOfStreamException">The peer closed the connection.</exception>
    internal static async Task<MwbAuthenticatedStream> OpenAsync(
        Stream network, string securityCode, byte purpose, CancellationToken ct)
    {
        var clientHello = NewHello(purpose, ClientRole);
        await SendHelloAsync(network, clientHello, ct).ConfigureAwait(false);

        // An older peer may never send a whole hello, so its first bytes decide.
        var serverHello = new byte[HelloSize];
        await network.ReadExactlyAsync(serverHello.AsMemory(0, ProtocolSize), ct).ConfigureAwait(false);
        if (!IsHello(serverHello))
        {
            throw new InvalidDataException("The peer does not speak the PowerToys 0.103 encryption scheme.");
        }

        await network.ReadExactlyAsync(serverHello.AsMemory(ProtocolSize), ct).ConfigureAwait(false);
        CheckHello(serverHello, purpose, ServerRole);
        return await ConfirmAsync(
            FromHellos(network, securityCode, clientHello, serverHello, isClient: true), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Set up the accepting side, whose caller has read the first
    /// <see cref="ProtocolSize"/> bytes and seen <see cref="IsHello"/>.
    /// Otherwise as <see cref="OpenAsync"/>.
    /// </summary>
    internal static async Task<MwbAuthenticatedStream> AcceptAsync(
        Stream network, string securityCode, byte purpose, CancellationToken ct)
    {
        var clientHello = new byte[HelloSize];
        Protocol.CopyTo(clientHello);
        await network.ReadExactlyAsync(clientHello.AsMemory(ProtocolSize), ct).ConfigureAwait(false);
        CheckHello(clientHello, purpose, ClientRole);

        var serverHello = NewHello(purpose, ServerRole);
        await SendHelloAsync(network, serverHello, ct).ConfigureAwait(false);
        return await ConfirmAsync(
            FromHellos(network, securityCode, clientHello, serverHello, isClient: false), ct).ConfigureAwait(false);
    }

    /// <summary>The stream two hellos and the security code determine, before any record.</summary>
    internal static MwbAuthenticatedStream FromHellos(
        Stream network, string securityCode, ReadOnlySpan<byte> clientHello, ReadOnlySpan<byte> serverHello, bool isClient)
    {
        Span<byte> transcript = stackalloc byte[2 * HelloSize];
        clientHello.CopyTo(transcript);
        serverHello.CopyTo(transcript[HelloSize..]);
        Span<byte> keys = stackalloc byte[2 * KeySize];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(securityCode, transcript, keys, KeyDerivationIterations, HashAlgorithmName.SHA512);
            var clientKey = keys[..KeySize];
            var serverKey = keys[KeySize..];
            return isClient
                ? new MwbAuthenticatedStream(network, clientKey, serverKey)
                : new MwbAuthenticatedStream(network, serverKey, clientKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Nothing to say is not the same as "nothing more follows".
        while (!buffer.IsEmpty)
        {
            var part = buffer[..Math.Min(buffer.Length, MaxPayload)];
            await WriteRecordAsync(part, cancellationToken).ConfigureAwait(false);
            buffer = buffer[part.Length..];
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Tell the peer that nothing more follows. No write is possible afterwards.</summary>
    internal async Task CompleteWritingAsync(CancellationToken ct)
    {
        await WriteRecordAsync(ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
        _writingComplete = true;
    }

    /// <summary>Returns 0 only once the peer has ended its writing.</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty || _peerComplete)
        {
            return 0;
        }

        if (_plaintextLength == 0)
        {
            _plaintextLength = await ReadRecordAsync(cancellationToken).ConfigureAwait(false);
            _plaintextOffset = 0;
            if (_plaintextLength == 0)
            {
                _peerComplete = true;
                return 0;
            }
        }

        var count = Math.Min(_plaintextLength, buffer.Length);
        _plaintext.AsMemory(_plaintextOffset, count).CopyTo(buffer);
        _plaintextOffset += count;
        _plaintextLength -= count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
        // Every record goes to the network as it is written.
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => _network.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw AsyncOnly();

    public override void Write(byte[] buffer, int offset, int count) => throw AsyncOnly();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _sealer.Dispose();
            _opener.Dispose();
            CryptographicOperations.ZeroMemory(_plaintext);
        }

        base.Dispose(disposing);
    }

    private static NotSupportedException AsyncOnly() => new("The MWB stream is read and written asynchronously only.");

    private static byte[] NewHello(byte purpose, byte role)
    {
        var hello = new byte[HelloSize];
        Protocol.CopyTo(hello);
        hello[ProtocolSize] = purpose;
        hello[ProtocolSize + 1] = role;
        RandomNumberGenerator.Fill(hello.AsSpan(HelloSize - ChallengeSize));
        return hello;
    }

    // The role check also refuses an endpoint that echoes our own bytes.
    private static void CheckHello(ReadOnlySpan<byte> hello, byte purpose, byte role)
    {
        if (hello[ProtocolSize] != purpose || hello[ProtocolSize + 1] != role)
        {
            throw new InvalidDataException("The peer's hello is for another MWB channel or role.");
        }
    }

    private static async Task SendHelloAsync(Stream network, byte[] hello, CancellationToken ct)
    {
        await network.WriteAsync(hello, ct).ConfigureAwait(false);
        await network.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The first record of each direction is empty and proves that its sender
    /// derived the same keys. It does not end the direction.
    /// </summary>
    internal static async Task<MwbAuthenticatedStream> ConfirmAsync(MwbAuthenticatedStream stream, CancellationToken ct)
    {
        try
        {
            await stream.WriteRecordAsync(ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
            if (await stream.ReadRecordAsync(ct).ConfigureAwait(false) != 0)
            {
                throw new InvalidDataException("The peer sent data before it confirmed the connection.");
            }

            return stream;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new AuthenticationTagMismatchException("The peer has a different security code.", ex);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task WriteRecordAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        // A second write would seal over the buffer the first one is sending.
        if (Interlocked.Exchange(ref _writing, 1) != 0)
        {
            throw new InvalidOperationException("Another write to this MWB stream is still running.");
        }

        try
        {
            if (_writingComplete)
            {
                throw new InvalidOperationException("Writing to this MWB stream has ended.");
            }

            if (_sendFaulted)
            {
                throw new IOException("An earlier write to this MWB stream failed.");
            }

            _sendFaulted = true;
            var record = Seal(data.Span);
            await _network.WriteAsync(_sendBuffer.AsMemory(0, record), ct).ConfigureAwait(false);
            _sendFaulted = false;
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
        }
    }

    private int Seal(ReadOnlySpan<byte> data)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        NextNonce(nonce, ref _sendSequence);
        var length = _sendBuffer.AsSpan(0, LengthSize);
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)data.Length);
        _sealer.Encrypt(
            nonce,
            data,
            _sendBuffer.AsSpan(LengthSize, data.Length),
            _sendBuffer.AsSpan(LengthSize + data.Length, TagSize),
            associatedData: length);
        return LengthSize + data.Length + TagSize;
    }

    /// <summary>Reads one record into <c>_plaintext</c> and returns its length.</summary>
    private async Task<int> ReadRecordAsync(CancellationToken ct)
    {
        if (_receiveFaulted)
        {
            throw new IOException("An earlier read from this MWB stream failed.");
        }

        _receiveFaulted = true;
        await _network.ReadExactlyAsync(_receiveBuffer.AsMemory(0, LengthSize), ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt16BigEndian(_receiveBuffer);
        if (length > MaxPayload)
        {
            throw new InvalidDataException($"The peer announced a record of {length} bytes; the limit is {MaxPayload}.");
        }

        await _network.ReadExactlyAsync(_receiveBuffer.AsMemory(LengthSize, length + TagSize), ct).ConfigureAwait(false);
        Unseal(length);
        _receiveFaulted = false;
        return length;
    }

    private void Unseal(int length)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        NextNonce(nonce, ref _receiveSequence);
        _opener.Decrypt(
            nonce,
            _receiveBuffer.AsSpan(LengthSize, length),
            _receiveBuffer.AsSpan(LengthSize + length, TagSize),
            _plaintext.AsSpan(0, length),
            associatedData: _receiveBuffer.AsSpan(0, LengthSize));
    }

    // A nonce must never repeat under one key. PowerToys stops at the same
    // number; at 1,000 records a second that is 49 days, and the reconnector
    // then starts a connection with new keys.
    private static void NextNonce(Span<byte> nonce, ref uint sequence)
    {
        if (sequence == uint.MaxValue)
        {
            throw new IOException("This MWB connection has used up its record numbers.");
        }

        nonce.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(nonce[(NonceSize - sizeof(uint))..], sequence++);
    }
}
