using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// One paired peer, identified by its SPKI SHA-256 fingerprint. The
/// fingerprint is stable across restarts because each side keeps its key
/// (<see cref="Crypto.NativeIdentity"/>); the certificate around it is
/// rebuilt, the public key is not.
/// </summary>
/// <param name="DialEndpoint">
/// Where this host connects to the peer (<c>address:port</c>, as
/// <see cref="System.Net.IPEndPoint.TryParse(string, out System.Net.IPEndPoint?)"/>
/// reads it): set on the side that joined, which dialled the inviter; null on
/// the inviter, which waits for the joiner to connect (#29). Files written
/// before #29 have none.
/// </param>
public sealed record PairedPeer(
    [property: JsonPropertyName("id")] uint Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("fingerprint")] string FingerprintHex,
    [property: JsonPropertyName("pairedAtUnixSeconds")] long PairedAtUnixSeconds,
    [property: JsonPropertyName("dialEndpoint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DialEndpoint = null);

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
/// <para>
/// A save never leaves a half-written file (#30): saves run one at a
/// time, each writes <c>peers.json.tmp</c>, flushes it to disk and swaps
/// it in, keeping the previous file as <c>peers.json.bak</c>. A file that
/// is not valid JSON is moved aside on load rather than overwritten by the
/// next save.
/// </para>
/// <para>
/// A session lives only as long as the pin that authenticated it (#27):
/// <see cref="TryGetPinned"/> hands out a token that is cancelled when the
/// pin is removed, re-paired under another id or gone after a load.
/// </para>
/// </remarks>
public sealed class PeerCertificateStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly string _path;
    private readonly Func<string, Stream> _openTemp;
    private Dictionary<string, PairedPeer> _peers = new(StringComparer.OrdinalIgnoreCase);

    // One per pinned fingerprint a session was authenticated with
    // (TryGetPinned), cancelled when that pin goes away. Never disposed: a
    // session may register on the token after the cancel, and its callback
    // then runs at once.
    private readonly Dictionary<string, CancellationTokenSource> _unpinned = new(StringComparer.OrdinalIgnoreCase);

    public PeerCertificateStore(string? path = null)
        : this(path ?? DefaultPath, static tempPath => new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
    {
    }

    /// <param name="openTemp">Opens the temporary file a save writes; tests replace it to fail mid-write.</param>
    internal PeerCertificateStore(string path, Func<string, Stream> openTemp)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _openTemp = openTemp ?? throw new ArgumentNullException(nameof(openTemp));
    }

    /// <summary>
    /// Default location: <c>%ProgramData%\otak-kvm\peers.json</c>.
    /// </summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "peers.json");

    public string FilePath => _path;

    private string TempPath => _path + ".tmp";

    private string BackupPath => _path + ".bak";

    /// <summary>
    /// Replace the in-memory peers with the file's. A missing file leaves
    /// the store empty. Entries without a fingerprint are skipped; of two
    /// with the same fingerprint the later wins.
    /// </summary>
    /// <returns>
    /// <see langword="null"/>, or where a file that was not valid JSON was
    /// moved (<c>peers.json.&lt;UTC yyyyMMdd-HHmmss-fff&gt;.unreadable</c>);
    /// the store is then empty and the next save does not overwrite it.
    /// </returns>
    /// <exception cref="IOException">The file exists but could not be read or moved aside.</exception>
    public async Task<string?> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        List<PairedPeer?>? peers;
        try
        {
            await using var stream = File.OpenRead(_path);
            peers = await JsonSerializer.DeserializeAsync<List<PairedPeer?>>(stream, Options, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            var aside = $"{_path}.{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.unreadable";
            File.Move(_path, aside);
            Replace(new(StringComparer.OrdinalIgnoreCase));
            return aside;
        }

        var loaded = new Dictionary<string, PairedPeer>(StringComparer.OrdinalIgnoreCase);
        foreach (var peer in peers ?? [])
        {
            if (peer is not null && !string.IsNullOrEmpty(peer.FingerprintHex))
            {
                loaded[peer.FingerprintHex] = peer;
            }
        }

        Replace(loaded);
        return null;
    }

    private void Replace(Dictionary<string, PairedPeer> peers)
    {
        List<CancellationTokenSource> revoked = [];
        lock (_gate)
        {
            foreach (var (fingerprint, peer) in _peers)
            {
                if ((!peers.TryGetValue(fingerprint, out var kept) || kept.Id != peer.Id)
                    && TakeUnpinned(fingerprint) is { } source)
                {
                    revoked.Add(source);
                }
            }

            _peers = peers;
        }

        revoked.ForEach(static source => source.Cancel());   // outside the lock: the callbacks end sessions
    }

    /// <summary>
    /// Write the current peers to the file. On failure the previous file is
    /// unchanged and the exception propagates.
    /// </summary>
    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Taken inside the save gate, so the last save writes the latest peers.
            List<PairedPeer> snapshot;
            lock (_gate)
            {
                snapshot = _peers.Values.ToList();
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
            try
            {
                await using (var stream = _openTemp(TempPath))
                {
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    if (stream is FileStream file)
                    {
                        file.Flush(flushToDisk: true);
                    }
                    else
                    {
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }
                }

                if (File.Exists(_path))
                {
                    File.Replace(TempPath, _path, BackupPath, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(TempPath, _path);
                }
            }
            catch
            {
                TryDeleteTemp();
                throw;
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private void TryDeleteTemp()
    {
        try
        {
            File.Delete(TempPath);
        }
        catch (Exception)
        {
            // The next save truncates it anyway.
        }
    }

    public bool Contains(string fingerprintHex)
    {
        lock (_gate)
        {
            return _peers.ContainsKey(fingerprintHex);
        }
    }

    /// <summary>
    /// Looks up the peer pinned with <paramref name="fingerprintHex"/>, and a
    /// token that is cancelled once that pin is removed or re-paired under
    /// another id, so a session it authenticated can end with it (#27).
    /// </summary>
    public bool TryGetPinned(
        string fingerprintHex, [NotNullWhen(true)] out PairedPeer? peer, out CancellationToken unpinned)
    {
        ArgumentNullException.ThrowIfNull(fingerprintHex);
        lock (_gate)
        {
            if (_peers.TryGetValue(fingerprintHex, out var found))
            {
                if (!_unpinned.TryGetValue(fingerprintHex, out var source))
                {
                    source = new CancellationTokenSource();
                    _unpinned[fingerprintHex] = source;
                }

                peer = found;
                unpinned = source.Token;
                return true;
            }
        }

        peer = null;
        unpinned = CancellationToken.None;
        return false;
    }

    internal bool TryGet(string fingerprintHex, out PairedPeer? peer)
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

    /// <summary>Re-pairing a fingerprint under another id ends its sessions.</summary>
    public void Upsert(PairedPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        CancellationTokenSource? revoked = null;
        lock (_gate)
        {
            if (_peers.TryGetValue(peer.FingerprintHex, out var existing) && existing.Id != peer.Id)
            {
                revoked = TakeUnpinned(peer.FingerprintHex);
            }

            _peers[peer.FingerprintHex] = peer;
        }

        revoked?.Cancel();
    }

    /// <summary>Ends the sessions this pin authenticated.</summary>
    public bool Remove(string fingerprintHex)
    {
        CancellationTokenSource? revoked;
        lock (_gate)
        {
            if (!_peers.Remove(fingerprintHex))
            {
                return false;
            }

            revoked = TakeUnpinned(fingerprintHex);
        }

        revoked?.Cancel();   // outside the lock: the callbacks end sessions
        return true;
    }

    // Caller holds _gate.
    private CancellationTokenSource? TakeUnpinned(string fingerprintHex) =>
        _unpinned.Remove(fingerprintHex, out var source) ? source : null;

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
