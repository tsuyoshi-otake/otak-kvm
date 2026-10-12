using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using OtakKvm.Core;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>Which side of a pairing a <see cref="Spake2"/> run plays.</summary>
internal enum Spake2Role
{
    /// <summary>The machine that types the invitation code (sends the first share).</summary>
    Joiner,

    /// <summary>The machine that shows the invitation code (answers the request).</summary>
    Inviter,
}

/// <summary>
/// One side of a pairing in the SPAKE2 transcript: the machine id and name it
/// sent, and the fingerprint of the TLS certificate it presented as seen by
/// this connection.
/// </summary>
internal sealed record PairingParty(MachineId Id, string DisplayName, string FingerprintHex);

/// <summary>
/// SPAKE2 (RFC 9382) for the invitation code, over the 2048-bit MODP group of
/// RFC 3526 (group 14), so the 6-digit code never crosses the wire (#28).
/// </summary>
/// <remarks>
/// <para>Each run gives an attacker one guess of the code: a passive observer
/// learns nothing it can test offline, and an active one (a fake inviter or
/// joiner, or a relay in the middle) learns only whether its single guess was
/// right. The pairing service limits how many runs one invitation allows.</para>
/// <para>The transcript binds both machines' ids, names and the fingerprints of
/// the TLS certificates each side saw, so a relay that terminates TLS on both
/// sides (and so shows each a different certificate) fails the key
/// confirmation even when it forwards every message unchanged.</para>
/// <para>Group elements are quadratic residues modulo the safe prime p, the
/// subgroup of prime order q = (p - 1) / 2. M and N are fixed points derived
/// by hashing a label into that subgroup, so nobody knows their discrete
/// logarithms. <see cref="BigInteger.ModPow"/> is not constant-time; the run
/// limit is what bounds what timing could reveal.</para>
/// </remarks>
internal sealed class Spake2
{
    /// <summary>Bytes of an encoded group element (a share).</summary>
    public const int ElementBytes = 256;

    /// <summary>Bytes of a key confirmation.</summary>
    public const int ConfirmationBytes = 32;

    /// <summary>Protocol label: the transcript's context and the hash salt.</summary>
    internal const string Context = "otak-kvm/pairing/v2";

    // Scalars and hash-to-group values are taken from 2176 bits, so reducing
    // them modulo a 2048-bit number leaves a negligible bias.
    private const int WideBytes = 272;

    // RFC 3526 section 3: p = 2^2048 - 2^1984 - 1 + 2^64 * ( [2^1918 pi] + 124476 ).
    private const string PrimeHex =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD1" +
        "29024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245" +
        "E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3D" +
        "C2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
        "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9" +
        "DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
        "15728E5A8AACAA68FFFFFFFFFFFFFFFF";

    internal static readonly BigInteger P = FromBytes(Convert.FromHexString(PrimeHex));
    internal static readonly BigInteger Q = (P - 1) / 2;

    // 2 is a quadratic residue because p = 7 (mod 8), so it generates the subgroup.
    private static readonly BigInteger G = 2;
    internal static readonly BigInteger M = HashToGroup(Context + " M");
    internal static readonly BigInteger N = HashToGroup(Context + " N");

    private readonly Spake2Role _role;
    private readonly BigInteger _w;
    private readonly BigInteger _scalar;

    private Spake2(Spake2Role role, string code, BigInteger scalar)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        if (scalar.Sign <= 0 || scalar >= Q)
        {
            throw new ArgumentOutOfRangeException(nameof(scalar));
        }

        _role = role;
        _w = DeriveW(code);
        _scalar = scalar;
        var blind = role == Spake2Role.Joiner ? M : N;
        Share = Encode(BigInteger.ModPow(G, scalar, P) * BigInteger.ModPow(blind, _w, P) % P);
    }

    /// <summary>This side's share: g^x·M^w for the joiner, g^y·N^w for the inviter.</summary>
    public byte[] Share { get; }

    /// <summary>Start a run with a fresh random scalar.</summary>
    public static Spake2 Start(Spake2Role role, string code) => new(role, code, RandomScalar());

    /// <summary>Start a run with a chosen scalar (1 to q - 1), for tests.</summary>
    internal static Spake2 StartWithScalar(Spake2Role role, string code, BigInteger scalar) =>
        new(role, code, scalar);

    /// <summary>
    /// Combine the peer's share with this side's and derive both key
    /// confirmations. False when the peer's share is not an element of the
    /// subgroup (wrong length, out of range, the identity or of the wrong
    /// order) or the shared key is the identity.
    /// </summary>
    public bool TryFinish(
        ReadOnlySpan<byte> peerShare,
        PairingParty joiner,
        PairingParty inviter,
        [NotNullWhen(true)] out Spake2Confirmation? confirmation)
    {
        ArgumentNullException.ThrowIfNull(joiner);
        ArgumentNullException.ThrowIfNull(inviter);
        confirmation = null;
        if (!TryDecodeElement(peerShare, out var peer))
        {
            return false;
        }

        // Remove the peer's blinding (its inverse is its power q - w, as its
        // order is q), then raise to this side's scalar.
        var peerBlind = _role == Spake2Role.Joiner ? N : M;
        var unblinded = peer * BigInteger.ModPow(peerBlind, Q - _w, P) % P;
        var key = BigInteger.ModPow(unblinded, _scalar, P);
        if (key.IsOne)
        {
            return false;
        }

        var (joinerShare, inviterShare) = _role == Spake2Role.Joiner
            ? (Share, peerShare.ToArray())
            : (peerShare.ToArray(), Share);
        var transcript = Transcript(joiner, inviter, joinerShare, inviterShare, Encode(key), Encode(_w));

        // RFC 9382 section 4: Ka is the second half of Hash(TT); the
        // confirmation keys come from it, one per direction.
        var ka = SHA512.HashData(transcript).AsSpan(32).ToArray();
        var keys = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            ikm: ka,
            outputLength: 2 * ConfirmationBytes,
            salt: [],
            info: Encoding.UTF8.GetBytes("ConfirmationKeys" + Context));
        var fromJoiner = HMACSHA256.HashData(keys.AsSpan(0, ConfirmationBytes), transcript);
        var fromInviter = HMACSHA256.HashData(keys.AsSpan(ConfirmationBytes), transcript);
        CryptographicOperations.ZeroMemory(ka);
        CryptographicOperations.ZeroMemory(keys);

        confirmation = _role == Spake2Role.Joiner
            ? new Spake2Confirmation(fromJoiner, fromInviter)
            : new Spake2Confirmation(fromInviter, fromJoiner);
        return true;
    }

    internal static BigInteger DeriveW(string code)
    {
        var wide = HKDF.DeriveKey(
            HashAlgorithmName.SHA512,
            ikm: Encoding.UTF8.GetBytes(code),
            outputLength: WideBytes,
            salt: Encoding.UTF8.GetBytes(Context),
            info: Encoding.UTF8.GetBytes("w"));
        return FromBytes(wide) % Q;
    }

    private static BigInteger RandomScalar()
    {
        var wide = RandomNumberGenerator.GetBytes(WideBytes);
        try
        {
            return FromBytes(wide) % (Q - 1) + 1;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wide);
        }
    }

    // Square a hash of the label: the result is a quadratic residue, and
    // nobody knows its discrete logarithm.
    private static BigInteger HashToGroup(string label)
    {
        var wide = HKDF.DeriveKey(
            HashAlgorithmName.SHA512,
            ikm: Encoding.UTF8.GetBytes(label),
            outputLength: WideBytes,
            salt: [],
            info: Encoding.UTF8.GetBytes("hash-to-group"));
        var point = BigInteger.ModPow(FromBytes(wide) % P, 2, P);
        if (point <= BigInteger.One)
        {
            throw new InvalidOperationException($"Hash-to-group produced a degenerate point for {label}.");
        }

        return point;
    }

    /// <summary>An element of the order-q subgroup other than the identity, encoded canonically.</summary>
    internal static bool TryDecodeElement(ReadOnlySpan<byte> encoded, out BigInteger element)
    {
        element = default;
        if (encoded.Length != ElementBytes)
        {
            return false;
        }

        var value = new BigInteger(encoded, isUnsigned: true, isBigEndian: true);
        if (value <= BigInteger.One || value >= P || !BigInteger.ModPow(value, Q, P).IsOne)
        {
            return false;
        }

        element = value;
        return true;
    }

    internal static byte[] Encode(BigInteger value)
    {
        var bytes = new byte[ElementBytes];
        var count = value.GetByteCount(isUnsigned: true);
        value.TryWriteBytes(bytes.AsSpan(ElementBytes - count), out _, isUnsigned: true, isBigEndian: true);
        return bytes;
    }

    private static BigInteger FromBytes(ReadOnlySpan<byte> bytes) =>
        new(bytes, isUnsigned: true, isBigEndian: true);

    // RFC 9382 section 4: every field is prefixed with its length as 8 bytes,
    // little-endian. The identities stand for A and B.
    private static byte[] Transcript(
        PairingParty joiner, PairingParty inviter,
        byte[] joinerShare, byte[] inviterShare, byte[] key, byte[] w)
    {
        using var buffer = new MemoryStream();
        Append(buffer, Encoding.UTF8.GetBytes(Context));
        AppendParty(buffer, joiner);
        AppendParty(buffer, inviter);
        Append(buffer, joinerShare);
        Append(buffer, inviterShare);
        Append(buffer, key);
        Append(buffer, w);
        return buffer.ToArray();
    }

    private static void AppendParty(MemoryStream buffer, PairingParty party)
    {
        var id = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(id, party.Id.Value);
        Append(buffer, id);
        Append(buffer, Encoding.UTF8.GetBytes(party.FingerprintHex.ToUpperInvariant()));
        Append(buffer, Encoding.UTF8.GetBytes(party.DisplayName));
    }

    private static void Append(MemoryStream buffer, ReadOnlySpan<byte> field)
    {
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)field.Length);
        buffer.Write(length);
        buffer.Write(field);
    }
}

/// <summary>The key confirmations of one finished <see cref="Spake2"/> run.</summary>
internal sealed class Spake2Confirmation
{
    private readonly byte[] _expectedFromPeer;

    internal Spake2Confirmation(byte[] mine, byte[] expectedFromPeer)
    {
        Mine = mine;
        _expectedFromPeer = expectedFromPeer;
    }

    /// <summary>The confirmation this side sends.</summary>
    public byte[] Mine { get; }

    /// <summary>
    /// True when <paramref name="received"/> is the peer's confirmation for
    /// the same transcript, which proves it used the same code and saw the
    /// same machines and certificates. Constant-time.
    /// </summary>
    public bool Verify(ReadOnlySpan<byte> received) =>
        CryptographicOperations.FixedTimeEquals(_expectedFromPeer, received);
}
