using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// One paired peer, identified by its SPKI SHA-256 fingerprint. The
/// fingerprint is stable across cert regenerations because we never
/// regenerate the ECDH / signing key once pairing has succeeded (the
/// cert's X.509 bytes can rotate but the public key doesn't).
/// </summary>
public sealed record PairedPeer(
    [property: JsonPropertyName("id")] uint Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("fingerprint")] string FingerprintHex,
    [property: JsonPropertyName("pairedAtUnixSeconds")] long PairedAtUnixSeconds);

/// <summary>
/// Persisted set of paired peers. Serialized as JSON to
/// <c>%ProgramData%\otak-kvm\peers.json</c> so the Service (running as
/// LocalSystem) and the UI can both read it, and it survives service
/// restarts and reboots.
/// </summary>
/// <remarks>
/// <para>
/// SPKI pinning means TLS validation doesn't care about the cert chain
/// or expiry — only that <c>SHA-256(SubjectPublicKeyInfo)</c> matches a
/// fingerprint in this store. That matches how MFi / WebAuthn / SSH host
/// keys are typically pinned, and sidesteps the usual PKI rotation dance.
/// </para>
/// </remarks>
public sealed class PeerCertificateStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly Lock _gate = new();
    private readonly string _path;
    private Dictionary<string, PairedPeer> _peers = new(StringComparer.OrdinalIgnoreCase);

    public PeerCertificateStore(string? path = null)
    {
        _path = path ?? DefaultPath;
    }

    /// <summary>
    /// Default location: <c>%ProgramData%\otak-kvm\peers.json</c>.
    /// </summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "peers.json");

    public string FilePath => _path;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
        {
            return;
        }

        await using var stream = File.OpenRead(_path);
        var peers = await JsonSerializer.DeserializeAsync<List<PairedPeer>>(stream, Options, ct)
            .ConfigureAwait(false);
        lock (_gate)
        {
            _peers = peers?.ToDictionary(p => p.FingerprintHex, p => p, StringComparer.OrdinalIgnoreCase)
                ?? new(StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        var dir = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        List<PairedPeer> snapshot;
        lock (_gate)
        {
            snapshot = _peers.Values.ToList();
        }

        await using var stream = File.Create(_path);
        await JsonSerializer.SerializeAsync(stream, snapshot, Options, ct).ConfigureAwait(false);
    }

    public bool Contains(string fingerprintHex)
    {
        lock (_gate)
        {
            return _peers.ContainsKey(fingerprintHex);
        }
    }

    public bool TryGet(string fingerprintHex, out PairedPeer? peer)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(fingerprintHex, out var found))
            {
                peer = found;
                return true;
            }
        }

        peer = null;
        return false;
    }

    public void Upsert(PairedPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        lock (_gate)
        {
            _peers[peer.FingerprintHex] = peer;
        }
    }

    public bool Remove(string fingerprintHex)
    {
        lock (_gate)
        {
            return _peers.Remove(fingerprintHex);
        }
    }

    public IReadOnlyCollection<PairedPeer> Snapshot()
    {
        lock (_gate)
        {
            return _peers.Values.ToArray();
        }
    }

    /// <summary>
    /// Compute SHA-256 of the SubjectPublicKeyInfo section of
    /// <paramref name="cert"/> and format it as an uppercase hex string.
    /// </summary>
    public static string ComputeFingerprint(X509Certificate2 cert)
    {
        ArgumentNullException.ThrowIfNull(cert);
        var spki = cert.PublicKey.ExportSubjectPublicKeyInfo();
        var hash = SHA256.HashData(spki);
        return Convert.ToHexString(hash);
    }
}
