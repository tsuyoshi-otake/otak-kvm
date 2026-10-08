using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// AES-256-CBC-Zeros cipher pair, wire-compatible with MWB's
/// <c>Encryption.cs:93-113</c> / <c>:156-168</c>. A single <see cref="MwbCipher"/>
/// instance represents one connection (one direction's CBC chain is
/// preserved by <see cref="CryptoStream"/>; the return direction uses the
/// separate decryptor).
/// </summary>
/// <remarks>
/// For the fixed-salt schemes the same key + IV are used for encryption
/// and decryption in both directions (MWB uses a single
/// <c>AesCryptoServiceProvider</c>); <see cref="MwbCompat.PowerToysSalted"/>
/// needs one cipher per direction — see <see cref="MwbSecureStreams"/>. CBC
/// state chains within a single <see cref="CryptoStream"/>, so callers must
/// keep the CryptoStreams alive for the full session; do not wrap and
/// discard per packet.
/// </remarks>
public sealed class MwbCipher : IDisposable
{
    private readonly Aes _aes;
    private bool _disposed;

    public MwbCipher(byte[] key, byte[] iv)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(iv);
        if (key.Length != MwbKeyDerivation.AesKeySize)
        {
            throw new ArgumentException(
                $"Key must be {MwbKeyDerivation.AesKeySize} bytes.", nameof(key));
        }

        if (iv.Length != MwbKeyDerivation.AesIvSize)
        {
            throw new ArgumentException(
                $"IV must be {MwbKeyDerivation.AesIvSize} bytes.", nameof(iv));
        }

        _aes = Aes.Create();
        _aes.KeySize = 256;
        _aes.BlockSize = 128;
        _aes.Mode = CipherMode.CBC;
        _aes.Padding = PaddingMode.Zeros;
        _aes.Key = key;
        _aes.IV = iv;
    }

    /// <summary>
    /// Convenience constructor for the fixed-salt schemes: derive key + IV
    /// from the security code. Throws for <see cref="MwbCompat.PowerToysSalted"/>.
    /// </summary>
    public static MwbCipher FromSecurityCode(
        string securityCode,
        MwbCompat compat = MwbCompat.Garage) =>
        new(MwbKeyDerivation.DeriveKey(securityCode, compat), MwbKeyDerivation.DeriveIV());

    /// <summary>
    /// Wrap <paramref name="underlying"/> in an encrypting <see cref="CryptoStream"/>.
    /// Callers write plaintext; ciphertext is emitted to <paramref name="underlying"/>.
    /// </summary>
    public CryptoStream CreateEncryptingStream(Stream underlying)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(underlying);
        var encryptor = _aes.CreateEncryptor(_aes.Key, _aes.IV);
        return new CryptoStream(underlying, encryptor, CryptoStreamMode.Write, leaveOpen: true);
    }

    /// <summary>
    /// Wrap <paramref name="underlying"/> in a decrypting <see cref="CryptoStream"/>.
    /// Callers read plaintext; ciphertext is pulled from <paramref name="underlying"/>.
    /// </summary>
    public CryptoStream CreateDecryptingStream(Stream underlying)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(underlying);
        var decryptor = _aes.CreateDecryptor(_aes.Key, _aes.IV);
        return new CryptoStream(underlying, decryptor, CryptoStreamMode.Read, leaveOpen: true);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(MwbCipher));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _aes.Dispose();
    }
}
