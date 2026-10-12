using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service;

/// <summary>
/// Where each outbound legacy peer last connected: the winning control port
/// and MWB scheme, and the address it answered on. Persisted as JSON at
/// <c>%ProgramData%\otak-kvm\legacy-endpoints.json</c> so the first
/// reconnect round after a restart leads with what worked instead of
/// probing every candidate again, and can still reach the peer while its
/// name does not resolve.
/// </summary>
/// <remarks>
/// Entries are keyed by the configured host (case-insensitive). A record is
/// only a hint: <see cref="LegacyReconnector"/> ignores a remembered
/// candidate the configuration no longer offers, and a remembered address
/// that fails is just one failed dial. Nothing secret is stored.
/// </remarks>
internal sealed class LegacyEndpointHistory
{
    public string FilePath { get; }

    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, LegacyEndpointRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    public LegacyEndpointHistory(string? pathOverride = null, ILogger<LegacyEndpointHistory>? logger = null)
    {
        _logger = logger;
        FilePath = pathOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "otak-kvm",
            "legacy-endpoints.json");
        Load();
    }

    /// <summary>The last endpoint <paramref name="host"/> connected on, or null.</summary>
    public LegacyEndpointRecord? Get(string host)
    {
        lock (_gate)
        {
            return _records.TryGetValue(host.Trim(), out var record) ? record : null;
        }
    }

    /// <summary>
    /// Remembers the endpoint <paramref name="host"/> just connected on and
    /// writes the file when it changed. A write failure is logged
    /// (<see cref="KvmLogEvents.ReconnectHistoryFailed"/>); the record stays
    /// in memory for this run.
    /// </summary>
    public void Record(string host, LegacyConnectionCandidate candidate, IPAddress address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(address);
        var record = new LegacyEndpointRecord(candidate, address);
        lock (_gate)
        {
            var key = host.Trim();
            if (_records.TryGetValue(key, out var existing) && existing == record)
            {
                return;
            }

            _records[key] = record;
            Save();
        }
    }

    /// <summary>
    /// Reconnector options that start <paramref name="host"/> from its
    /// remembered endpoint and keep the record current.
    /// </summary>
    public LegacyReconnectorOptions OptionsFor(string host)
    {
        var remembered = Get(host);
        return new LegacyReconnectorOptions
        {
            InitialWinner = remembered?.Candidate,
            InitialAddress = remembered?.Address,
            WinnerChanged = (candidate, address) => Record(host, candidate, address),
        };
    }

    // Caller holds _gate. Written to a temporary file first so a crash
    // mid-write leaves the previous file, not a truncated one.
    private void Save()
    {
        var entries = _records
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new EntryDto(
                kvp.Key,
                kvp.Value.Candidate.Port,
                kvp.Value.Candidate.Compat.ToString(),
                kvp.Value.Address.ToString()))
            .ToList();
        var temp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(new HistoryDto(entries), SerializerOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(
                KvmLogEvents.ReconnectHistoryFailed,
                ex,
                "Legacy endpoint history {Path} could not be {Operation}; the next start probes every candidate",
                FilePath, "written");
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The next successful write replaces it.
            }
        }
    }

    private void Load()
    {
        if (!File.Exists(FilePath))
        {
            return;
        }

        HistoryDto? dto;
        try
        {
            using var stream = File.OpenRead(FilePath);
            dto = JsonSerializer.Deserialize<HistoryDto>(stream, SerializerOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(
                KvmLogEvents.ReconnectHistoryFailed,
                ex,
                "Legacy endpoint history {Path} could not be {Operation}; the next start probes every candidate",
                FilePath, "read");
            return;
        }

        var ignored = 0;
        foreach (var entry in dto?.Entries ?? [])
        {
            if (Parse(entry) is { } parsed)
            {
                _records[parsed.Host] = parsed.Record;
            }
            else
            {
                ignored++;
            }
        }

        if (ignored > 0)
        {
            _logger?.LogWarning(
                KvmLogEvents.ReconnectHistoryFailed,
                "Legacy endpoint history {Path} has {Count} unusable entries; they are ignored",
                FilePath, ignored);
        }
    }

    private static (string Host, LegacyEndpointRecord Record)? Parse(EntryDto? entry)
    {
        if (entry is null
            || string.IsNullOrWhiteSpace(entry.Host)
            || entry.Port is < 1 or > IPEndPoint.MaxPort
            || !Enum.TryParse<MwbCompat>(entry.Compat, ignoreCase: false, out var compat)
            || !Enum.IsDefined(compat)
            || !IPAddress.TryParse(entry.Address ?? string.Empty, out var address))
        {
            return null;
        }

        return (entry.Host.Trim(), new LegacyEndpointRecord(new LegacyConnectionCandidate(entry.Port, compat), address));
    }

    private sealed record HistoryDto(IReadOnlyList<EntryDto?>? Entries);

    private sealed record EntryDto(string? Host, int Port, string? Compat, string? Address);
}

/// <summary>One remembered endpoint of an outbound legacy peer.</summary>
/// <param name="Candidate">The control port and scheme that last won.</param>
/// <param name="Address">The address that answered (IPv6 zone id included).</param>
internal sealed record LegacyEndpointRecord(LegacyConnectionCandidate Candidate, IPAddress Address);
