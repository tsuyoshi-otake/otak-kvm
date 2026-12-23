using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Decides whether the first <see cref="MwbSecureStreams.ProbePacketBytes"/>
/// plaintext bytes of a peer's first packet are what the caller's channel
/// expects, given the magic number of the scheme being tried. Keeps the
/// packet-format knowledge with the channel that owns it.
/// </summary>
public delegate bool MwbFirstPacketValidator(ReadOnlySpan<byte> packetHead, uint magic);

/// <summary>
/// One of MWB's two TCP connections as its scheme setup sees it, owned by the
/// class that speaks the channel's packets.
/// </summary>
/// <param name="Purpose">The channel's number in a
/// <see cref="MwbCompat.PowerToysAuthenticated"/> hello, which binds the keys
/// to it: 0 for the control connection, 1 for the clipboard.</param>
/// <param name="FirstPacket">Recognises the channel's first packet; how the
/// older schemes are told apart.</param>
public sealed record MwbChannel(byte Purpose, MwbFirstPacketValidator FirstPacket);

/// <summary>
/// One MWB stream pair — encrypt + decrypt CryptoStreams over a single TCP
/// stream — plus the scheme it speaks and that scheme's magic number. The
/// only place that knows how each <see cref="MwbCompat"/> sets up its
/// ciphers.
/// </summary>
/// <remarks>
/// <para>
/// Setup per scheme, per direction, mirroring MWB / PowerToys:
/// </para>
/// <list type="bullet">
/// <item><see cref="MwbCompat.Garage"/>, <see cref="MwbCompat.PowerToys"/>:
/// key from the fixed salt, fixed IV, no header.</item>
/// <item><see cref="MwbCompat.PowerToysSalted"/>: the writer first sends a
/// cleartext header (random salt, then random IV) and encrypts with
/// PBKDF2-SHA512(code, salt, 100,000) and that IV (PowerToys
/// <c>Encryption.GetEncryptedStream</c> / <c>GetDecryptedStream</c>).</item>
/// <item><see cref="MwbCompat.PowerToysAuthenticated"/>: no CBC and no
/// priming block; <see cref="MwbAuthenticatedStream"/> is both streams.</item>
/// </list>
/// <para>
/// Then each direction carries one random block through its CryptoStream
/// (<see cref="MwbIvPriming"/>). This side's block is sent during setup;
/// the peer's header (salted) and block are consumed on the first read of
/// <see cref="DecryptStream"/> — like MWB, which does it on first access
/// of <c>DecryptedStream</c>. Setup therefore never waits for the peer,
/// so two sides that both write before they read cannot deadlock.
/// </para>
/// <para>
/// CBC state and record numbers live in the streams, so the caller must keep
/// these two for the whole connection. Disposal flushes the final CBC block,
/// so it can throw when the remote already reset the connection.
/// </para>
/// </remarks>
public sealed class MwbSecureStreams : IAsyncDisposable
{
    /// <summary>Plaintext bytes of the peer's first packet handed to a <see cref="MwbFirstPacketValidator"/>.</summary>
    public const int ProbePacketBytes = 32;

    /// <summary>Bound on how long an inbound peer may take to send enough bytes for detection.</summary>
    public static readonly TimeSpan DefaultDetectTimeout = TimeSpan.FromSeconds(10);

    // Fixed-salt peers: priming block + first packet head.
    private const int FixedProbeBytes = MwbIvPriming.BlockSize + ProbePacketBytes;

    // Salted peers: cleartext header in front of the same ciphertext.
    private const int SaltedProbeBytes = MwbKeyDerivation.SaltedHeaderSize + FixedProbeBytes;

    private static readonly MwbCompat[] FixedSchemes = [MwbCompat.PowerToys, MwbCompat.Garage];

    private readonly MwbCipher? _encryptCipher;
    private readonly MwbAuthenticatedStream? _authenticated;
    private bool _disposed;

    private MwbSecureStreams(
        MwbCompat compat,
        uint magic,
        MwbCipher encryptCipher,
        Stream encryptStream,
        PeerDecryptStream decryptStream)
    {
        Compat = compat;
        Magic = magic;
        _encryptCipher = encryptCipher;
        EncryptStream = encryptStream;
        DecryptStream = decryptStream;
    }

    private MwbSecureStreams(uint magic, MwbAuthenticatedStream authenticated)
    {
        Compat = MwbCompat.PowerToysAuthenticated;
        Magic = magic;
        _authenticated = authenticated;
        EncryptStream = authenticated;
        DecryptStream = authenticated;
    }

    /// <summary>Scheme this connection speaks (configured or detected).</summary>
    public MwbCompat Compat { get; }

    /// <summary><see cref="MwbMagicNumber"/> of <see cref="Compat"/> for the packet header check.</summary>
    public uint Magic { get; }

    /// <summary>Write plaintext here; ciphertext goes to the socket.</summary>
    public Stream EncryptStream { get; }

    /// <summary>
    /// Read plaintext here (async only); ciphertext comes from the socket.
    /// A peer that closes before its header / priming block is complete
    /// surfaces as <see cref="EndOfStreamException"/> from the first read.
    /// </summary>
    public Stream DecryptStream { get; }

    /// <summary>
    /// Tell the peer that nothing more follows. Only
    /// <see cref="MwbCompat.PowerToysAuthenticated"/> can say so; with the
    /// older schemes this does nothing and closing the connection has to do.
    /// </summary>
    public Task CompleteWritingAsync(CancellationToken ct = default) =>
        _authenticated?.CompleteWritingAsync(ct) ?? Task.CompletedTask;

    /// <summary>
    /// The other half of <see cref="CompleteWritingAsync"/>: wait for the peer
    /// to say that nothing more follows. Does nothing with the older schemes.
    /// </summary>
    /// <exception cref="InvalidDataException">More data came instead.</exception>
    /// <exception cref="EndOfStreamException">The connection closed without it,
    /// so what was read may be cut short.</exception>
    public async Task ReadEndAsync(CancellationToken ct = default)
    {
        if (_authenticated is not null
            && await _authenticated.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
        {
            throw new InvalidDataException("The peer sent more than it announced.");
        }
    }

    /// <summary>
    /// Set up the streams in a known scheme. Used by the side that dials.
    /// With the older schemes this writes our header (salted) and priming
    /// block and reads nothing. With
    /// <see cref="MwbCompat.PowerToysAuthenticated"/> it returns once the peer
    /// has proved the security code, so the caller bounds the time; see
    /// <see cref="MwbAuthenticatedStream.OpenAsync"/> for its exceptions.
    /// </summary>
    public static async Task<MwbSecureStreams> OpenAsync(
        Stream network,
        string securityCode,
        MwbCompat compat,
        MwbChannel channel,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentException.ThrowIfNullOrEmpty(securityCode);
        ArgumentNullException.ThrowIfNull(channel);

        var magic = MwbMagicNumber.Compute(securityCode, compat);
        if (compat == MwbCompat.PowerToysAuthenticated)
        {
            return new MwbSecureStreams(
                magic,
                await MwbAuthenticatedStream.OpenAsync(network, securityCode, channel.Purpose, ct).ConfigureAwait(false));
        }

        MwbCipher encryptCipher;
        PeerDecryptStream decryptStream;
        if (compat == MwbCompat.PowerToysSalted)
        {
            encryptCipher = await WriteSaltedHeaderAsync(network, securityCode, ct).ConfigureAwait(false);
            decryptStream = PeerDecryptStream.ForSaltedPeer(network, securityCode);
        }
        else
        {
            encryptCipher = MwbCipher.FromSecurityCode(securityCode, compat);
            decryptStream = PeerDecryptStream.ForKnownCipher(
                network, MwbCipher.FromSecurityCode(securityCode, compat));
        }

        return await CreatePrimedAsync(compat, magic, network, encryptCipher, decryptStream, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Set up the streams for an accepted connection whose scheme is not
    /// known yet. Reads the peer's first bytes (MWB, PowerToys and
    /// <see cref="OpenAsync"/> all write before they read). A
    /// <see cref="MwbCompat.PowerToysAuthenticated"/> peer names its scheme in
    /// the clear; for the others the bytes are trial-decrypted under each
    /// scheme until <paramref name="channel"/> recognises its first packet.
    /// Answers in the detected scheme. The probed bytes are replayed into
    /// <see cref="DecryptStream"/>, so the caller reads the peer's first
    /// packet as if nothing had been looked at.
    /// </summary>
    /// <param name="preferred">Fixed-salt scheme tried first; only changes
    /// the order of the trials, never which schemes are accepted.</param>
    /// <param name="detectTimeout">Bound for receiving the probe bytes, and
    /// for the whole setup of a <see cref="MwbCompat.PowerToysAuthenticated"/>
    /// peer; <see cref="DefaultDetectTimeout"/> when null.</param>
    /// <exception cref="InvalidDataException">No scheme produced a valid
    /// first packet: the security code differs, or the peer is not MWB.</exception>
    /// <exception cref="AuthenticationTagMismatchException">A
    /// <see cref="MwbCompat.PowerToysAuthenticated"/> peer has a different
    /// security code.</exception>
    /// <exception cref="TimeoutException">The peer sent too little within
    /// <paramref name="detectTimeout"/>.</exception>
    /// <exception cref="EndOfStreamException">The peer closed during detection.</exception>
    public static async Task<MwbSecureStreams> AcceptAsync(
        Stream network,
        string securityCode,
        MwbCompat preferred,
        MwbChannel channel,
        TimeSpan? detectTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentException.ThrowIfNullOrEmpty(securityCode);
        ArgumentNullException.ThrowIfNull(channel);
        var validator = channel.FirstPacket;

        var probe = new byte[SaltedProbeBytes];
        var probeLength = 0;
        MwbCompat? detected = null;
        byte[]? saltedDecryptKey = null;

        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(detectTimeout ?? DefaultDetectTimeout);
            try
            {
                const int helloStart = MwbAuthenticatedStream.ProtocolSize;
                await ReadExactlyAsync(network, probe.AsMemory(0, helloStart), timeout.Token).ConfigureAwait(false);
                probeLength = helloStart;
                if (MwbAuthenticatedStream.IsHello(probe))
                {
                    // Never falls back: who names this scheme gets it or nothing.
                    return new MwbSecureStreams(
                        MwbMagicNumber.Compute(securityCode, MwbCompat.PowerToysAuthenticated),
                        await MwbAuthenticatedStream.AcceptAsync(network, securityCode, channel.Purpose, timeout.Token)
                            .ConfigureAwait(false));
                }

                await ReadExactlyAsync(
                    network, probe.AsMemory(helloStart, FixedProbeBytes - helloStart), timeout.Token).ConfigureAwait(false);
                probeLength = FixedProbeBytes;
                foreach (var compat in FixedTrialOrder(preferred))
                {
                    if (FixedSchemeMatches(probe.AsSpan(0, FixedProbeBytes), securityCode, compat, validator))
                    {
                        detected = compat;
                        break;
                    }
                }

                if (detected is null)
                {
                    await ReadExactlyAsync(
                        network, probe.AsMemory(FixedProbeBytes, SaltedProbeBytes - FixedProbeBytes), timeout.Token)
                        .ConfigureAwait(false);
                    probeLength = SaltedProbeBytes;
                    saltedDecryptKey = SaltedSchemeKeyIfMatches(probe, securityCode, validator);
                    if (saltedDecryptKey is not null)
                    {
                        detected = MwbCompat.PowerToysSalted;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The peer did not finish its MWB stream setup within the detection timeout ({probeLength} bytes looked at).");
            }
        }

        if (detected is not { } scheme)
        {
            throw new InvalidDataException(
                "No MWB encryption scheme (Garage, PowerToys, PowerToys 0.101, PowerToys 0.103) produced a valid first packet: the security code differs or the peer is not Mouse Without Borders.");
        }

        var magic = MwbMagicNumber.Compute(securityCode, scheme);
        MwbCipher encryptCipher;
        PeerDecryptStream decryptStream;
        if (scheme == MwbCompat.PowerToysSalted)
        {
            var decryptCipher = new MwbCipher(
                saltedDecryptKey!,
                probe.AsSpan(MwbKeyDerivation.SaltSize, MwbKeyDerivation.AesIvSize).ToArray());
            CryptographicOperations.ZeroMemory(saltedDecryptKey);
            decryptStream = PeerDecryptStream.ForKnownCipher(
                new PrefixReplayStream(probe.AsSpan(MwbKeyDerivation.SaltedHeaderSize, FixedProbeBytes), network),
                decryptCipher);
            try
            {
                encryptCipher = await WriteSaltedHeaderAsync(network, securityCode, ct).ConfigureAwait(false);
            }
            catch
            {
                await decryptStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        else
        {
            encryptCipher = MwbCipher.FromSecurityCode(securityCode, scheme);
            decryptStream = PeerDecryptStream.ForKnownCipher(
                new PrefixReplayStream(probe.AsSpan(0, FixedProbeBytes), network),
                MwbCipher.FromSecurityCode(securityCode, scheme));
        }

        return await CreatePrimedAsync(scheme, magic, network, encryptCipher, decryptStream, ct)
            .ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            // Flushes the final CBC block to the socket. An authenticated
            // stream sends nothing: only CompleteWritingAsync says "the end".
            await EncryptStream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await DecryptStream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _encryptCipher?.Dispose();
            }
        }
    }

    private static async Task<MwbSecureStreams> CreatePrimedAsync(
        MwbCompat compat,
        uint magic,
        Stream network,
        MwbCipher encryptCipher,
        PeerDecryptStream decryptStream,
        CancellationToken ct)
    {
        Stream encryptStream;
        try
        {
            encryptStream = encryptCipher.CreateEncryptingStream(network);
        }
        catch
        {
            encryptCipher.Dispose();
            await decryptStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var streams = new MwbSecureStreams(compat, magic, encryptCipher, encryptStream, decryptStream);
        try
        {
            await MwbIvPriming.SendAsync(streams.EncryptStream, ct).ConfigureAwait(false);
        }
        catch
        {
            // The setup error is what the caller must see, not a secondary
            // flush failure on the same dead socket.
            try
            {
                await streams.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or CryptographicException)
            {
            }

            throw;
        }

        return streams;
    }

    private static IEnumerable<MwbCompat> FixedTrialOrder(MwbCompat preferred)
    {
        if (FixedSchemes.Contains(preferred))
        {
            yield return preferred;
        }

        foreach (var compat in FixedSchemes)
        {
            if (compat != preferred)
            {
                yield return compat;
            }
        }
    }

    private static bool FixedSchemeMatches(
        ReadOnlySpan<byte> ciphertext, string securityCode, MwbCompat compat, MwbFirstPacketValidator validator)
    {
        var key = MwbKeyDerivation.DeriveKey(securityCode, compat);
        try
        {
            return PacketHeadMatches(
                ciphertext, key, MwbKeyDerivation.DeriveIV(), MwbMagicNumber.Compute(securityCode, compat), validator);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <returns>The decrypt key when the salted scheme fits, else null.</returns>
    private static byte[]? SaltedSchemeKeyIfMatches(
        ReadOnlySpan<byte> probe, string securityCode, MwbFirstPacketValidator validator)
    {
        var header = probe[..MwbKeyDerivation.SaltedHeaderSize];
        var key = MwbKeyDerivation.DeriveSaltedKey(securityCode, header[..MwbKeyDerivation.SaltSize]);
        var matches = PacketHeadMatches(
            probe.Slice(MwbKeyDerivation.SaltedHeaderSize, FixedProbeBytes),
            key,
            header[MwbKeyDerivation.SaltSize..],
            MwbMagicNumber.Compute(securityCode, MwbCompat.PowerToysSalted),
            validator);
        if (matches)
        {
            return key;
        }

        CryptographicOperations.ZeroMemory(key);
        return null;
    }

    // ciphertext = priming block + first packet head. Block 0 decrypts
    // against the IV, block 1+ against the previous ciphertext block, so a
    // wrong IV only garbles the discarded priming block.
    private static bool PacketHeadMatches(
        ReadOnlySpan<byte> ciphertext, byte[] key, ReadOnlySpan<byte> iv, uint magic, MwbFirstPacketValidator validator)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        Span<byte> plain = stackalloc byte[FixedProbeBytes];
        if (!aes.TryDecryptCbc(ciphertext, iv, plain, out var written, PaddingMode.None)
            || written != FixedProbeBytes)
        {
            return false;
        }

        try
        {
            return validator(plain[MwbIvPriming.BlockSize..], magic);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static async Task<MwbCipher> WriteSaltedHeaderAsync(
        Stream network, string securityCode, CancellationToken ct)
    {
        var header = RandomNumberGenerator.GetBytes(MwbKeyDerivation.SaltedHeaderSize);
        var cipher = SaltedCipher(securityCode, header);
        try
        {
            await network.WriteAsync(header, ct).ConfigureAwait(false);
            await network.FlushAsync(ct).ConfigureAwait(false);
            return cipher;
        }
        catch
        {
            cipher.Dispose();
            throw;
        }
    }

    private static MwbCipher SaltedCipher(string securityCode, ReadOnlySpan<byte> header)
    {
        var key = MwbKeyDerivation.DeriveSaltedKey(securityCode, header[..MwbKeyDerivation.SaltSize]);
        try
        {
            return new MwbCipher(key, header[MwbKeyDerivation.SaltSize..].ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var n = await stream.ReadAsync(destination[total..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException(
                    $"Peer closed during MWB stream setup ({total}/{destination.Length} bytes).");
            }

            total += n;
        }
    }

    /// <summary>
    /// Decrypting side of the pair. On first read it takes the peer's
    /// salted header off the socket when the cipher is not known yet,
    /// creates the CryptoStream and discards the peer's priming block. A
    /// failed first read leaves the stream faulted: the bytes it consumed
    /// are gone, so a retry would decrypt out of step.
    /// </summary>
    private sealed class PeerDecryptStream : Stream
    {
        private readonly Stream _source;
        private readonly string? _saltedSecurityCode;
        private MwbCipher? _cipher;
        private CryptoStream? _crypto;
        private bool _primed;
        private bool _faulted;

        private PeerDecryptStream(Stream source, MwbCipher? cipher, string? saltedSecurityCode)
        {
            _source = source;
            _cipher = cipher;
            _saltedSecurityCode = saltedSecurityCode;
        }

        public static PeerDecryptStream ForKnownCipher(Stream source, MwbCipher cipher) =>
            new(source, cipher, saltedSecurityCode: null);

        public static PeerDecryptStream ForSaltedPeer(Stream network, string securityCode) =>
            new(network, cipher: null, securityCode);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_primed)
            {
                await PrimeAsync(cancellationToken).ConfigureAwait(false);
            }

            return await _crypto!.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The MWB decrypt stream is read asynchronously only.");

        public override void Flush()
        {
            // Read-only: nothing buffered for writing.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Read-mode CryptoStream has nothing to flush, so the default
        // DisposeAsync (which calls this) is enough.
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    _crypto?.Dispose();
                }
                finally
                {
                    _cipher?.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private async Task PrimeAsync(CancellationToken ct)
        {
            if (_faulted)
            {
                throw new IOException("MWB stream setup already failed on this connection.");
            }

            try
            {
                if (_cipher is null)
                {
                    var header = new byte[MwbKeyDerivation.SaltedHeaderSize];
                    await MwbSecureStreams.ReadExactlyAsync(_source, header, ct).ConfigureAwait(false);
                    _cipher = SaltedCipher(_saltedSecurityCode!, header);
                }

                _crypto = _cipher.CreateDecryptingStream(_source);
                await MwbIvPriming.ReceiveAsync(_crypto, ct).ConfigureAwait(false);
                _primed = true;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }
    }
}
