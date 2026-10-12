using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// Independent re-implementation of PowerToys Mouse Without Borders
/// v0.101's stream encryption, written from its source
/// (<c>App/Core/Encryption.cs</c> <c>GetEncryptedStream</c> /
/// <c>GetDecryptedStream</c> / <c>Get24BitHash</c>, <c>App/Core/Common.cs</c>
/// <c>SendOrReceiveARandomDataBlockPerInitialIV</c>). It deliberately uses
/// only BCL crypto — none of the production helpers (MwbKeyDerivation,
/// MwbCipher, MwbSecureStreams, MwbIvPriming, MwbMagicNumber) — so interop
/// tests against it catch a production deviation instead of mirroring it.
/// </summary>
internal static class PowerToysSaltedReference
{
    private const int SaltSize = 16;                  // Encryption.SaltSize
    private const int SymAlBlockSize = 16;            // Encryption.SymAlBlockSize
    private const int KeyDerivationIterations = 100000;
    private const int DerivedKeyLength = 32;

    /// <summary>
    /// <c>GetEncryptedStream</c>: write a random salt + IV header in the
    /// clear, then encrypt with PBKDF2-SHA512(code, salt) under that IV.
    /// </summary>
    public static Stream GetEncryptedStream(Stream network, string securityCode)
    {
        var header = new byte[SaltSize + SymAlBlockSize];
        RandomNumberGenerator.Fill(header);
        network.Write(header, 0, header.Length);

        var salt = header[..SaltSize];
        var iv = header[SaltSize..];
        return new CryptoStream(
            network, CreateAes().CreateEncryptor(GenLegalKey(securityCode, salt), iv), CryptoStreamMode.Write,
            leaveOpen: true);
    }

    /// <summary><c>GetDecryptedStream</c>: read the peer's salt + IV header, then decrypt.</summary>
    public static Stream GetDecryptedStream(Stream network, string securityCode)
    {
        var header = new byte[SaltSize + SymAlBlockSize];
        network.ReadExactly(header);

        var salt = header[..SaltSize];
        var iv = header[SaltSize..];
        return new CryptoStream(
            network, CreateAes().CreateDecryptor(GenLegalKey(securityCode, salt), iv), CryptoStreamMode.Read,
            leaveOpen: true);
    }

    /// <summary><c>SendOrReceiveARandomDataBlockPerInitialIV(st, send: true)</c>.</summary>
    public static void SendRandomBlock(Stream encryptedStream)
    {
        var ranData = RandomNumberGenerator.GetBytes(SymAlBlockSize);
        encryptedStream.Write(ranData, 0, ranData.Length);
    }

    /// <summary><c>SendOrReceiveARandomDataBlockPerInitialIV(st, send: false)</c>.</summary>
    public static void ReceiveRandomBlock(Stream decryptedStream)
    {
        var ranData = new byte[SymAlBlockSize];
        decryptedStream.ReadExactly(ranData);
    }

    /// <summary>
    /// <c>Get24BitHash</c>: SHA-512 of the 32-byte zero-padded low-byte
    /// code, 50,000 more SHA-512 rounds, then arithmetic packing.
    /// </summary>
    public static uint Get24BitHash(string securityCode)
    {
        var bytes = new byte[32];
        for (var i = 0; i < bytes.Length && i < securityCode.Length; i++)
        {
            bytes[i] = (byte)securityCode[i];
        }

        var hashValue = SHA512.HashData(bytes);
        for (var i = 0; i < 50000; i++)
        {
            hashValue = SHA512.HashData(hashValue);
        }

        return (uint)((hashValue[0] << 23) + (hashValue[1] << 16) + (hashValue[^1] << 8) + hashValue[2]);
    }

    private static byte[] GenLegalKey(string securityCode, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(securityCode, salt, KeyDerivationIterations, HashAlgorithmName.SHA512, DerivedKeyLength);

    private static Aes CreateAes()
    {
        var aes = Aes.Create();
        aes.KeySize = 256;
        aes.BlockSize = SymAlBlockSize * 8;
        aes.Padding = PaddingMode.Zeros;
        aes.Mode = CipherMode.CBC;
        return aes;
    }
}

/// <summary>
/// A PowerToys 0.101 endpoint of one TCP connection: like PowerToys'
/// <c>TcpSk.EncryptedStream</c> / <c>DecryptedStream</c> properties, the
/// encrypt side (header + random block) is set up eagerly and the decrypt
/// side on first read, so the endpoint writes before it reads.
/// </summary>
internal sealed class PowerToysSaltedEndpoint : IDisposable
{
    private readonly Stream _network;
    private readonly string _securityCode;
    private Stream? _decrypted;

    public PowerToysSaltedEndpoint(Stream network, string securityCode)
    {
        _network = network;
        _securityCode = securityCode;
        Encrypted = PowerToysSaltedReference.GetEncryptedStream(network, securityCode);
        PowerToysSaltedReference.SendRandomBlock(Encrypted);
        Decrypted = new LazyReadStream(GetDecrypted);
    }

    public Stream Encrypted { get; }

    public Stream Decrypted { get; }

    public void Dispose()
    {
        // Disposing the encrypt stream writes its final block, which is empty
        // because every packet is block-aligned, yet still a socket send. Once
        // otak has closed or reset the connection that send fails; nothing of
        // the conversation under test is lost, so teardown is best-effort.
        try
        {
            Encrypted.Dispose();
        }
        catch (IOException)
        {
        }

        _decrypted?.Dispose();
    }

    private Stream GetDecrypted()
    {
        if (_decrypted is null)
        {
            _decrypted = PowerToysSaltedReference.GetDecryptedStream(_network, _securityCode);
            PowerToysSaltedReference.ReceiveRandomBlock(_decrypted);
        }

        return _decrypted;
    }

    private sealed class LazyReadStream(Func<Stream> open) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => open().Read(buffer, offset, count);

        // PowerToys reads synchronously on its own thread; run the blocking
        // header read and key derivation off the caller's async context.
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var inner = await Task.Run(open, cancellationToken).ConfigureAwait(false);
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
