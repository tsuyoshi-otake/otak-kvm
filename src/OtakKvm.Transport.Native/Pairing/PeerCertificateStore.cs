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
/// <para>
/// A save never leaves a half-written file (#30): saves run one at a
/// time, each writes <c>peers.json.tmp</c>, flushes it to disk and swaps
/// it in, keeping the previous file as <c>peers.json.bak</c>. A file that
/// is not valid JSON is moved aside on load rather than overwritten by the
/// next save.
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
            lock (_gate)
            {
                _peers = new(StringComparer.OrdinalIgnoreCase);
            }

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

        lock (_gate)
        {
            _peers = loaded;
        }

        return null;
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
