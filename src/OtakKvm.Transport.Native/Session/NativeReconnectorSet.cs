using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Session;

/// <summary>
/// One <see cref="NativeReconnector"/> per pinned peer this host dials (#29):
/// the pins with a <see cref="PairedPeer.DialEndpoint"/>, i.e. the inviters
/// this host joined. <see cref="SyncAsync"/> follows the pin store: a new pin
/// starts a loop, a removed pin stops its loop (closing its session), and a
/// pin whose id or endpoint changed restarts it. Pins without an endpoint
/// (peers that joined this host) are left to dial in.
/// </summary>
/// <remarks>
/// Each loop is registered in the <see cref="ConnectionStatusRegistry"/> as
/// <c>(endpoint, "Native")</c> and unregistered when it stops.
/// </remarks>
public sealed class NativeReconnectorSet : IAsyncDisposable
{
    private readonly Func<PairedPeer, IPEndPoint, CancellationToken, Task<IPeer>> _connect;
    private readonly Func<IPeer, CancellationToken, Task> _onConnected;
    private readonly ILogger _logger;
    private readonly NativeReconnectorOptions _options;
    private readonly ConnectionStatusRegistry? _registry;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Keyed by fingerprint. Written under _gate; read by WakeAll from any thread.
    private volatile IReadOnlyDictionary<string, Entry> _entries =
        new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <param name="connect">Opens one session to the pin at the endpoint; throws when it cannot.</param>
    /// <param name="onConnected">Hands a session over; throws when it is rejected.</param>
    /// <param name="options">Per-loop options; <see cref="NativeReconnectorOptions.Status"/> is set per loop.</param>
    public NativeReconnectorSet(
        Func<PairedPeer, IPEndPoint, CancellationToken, Task<IPeer>> connect,
        Func<IPeer, CancellationToken, Task> onConnected,
        ILogger? logger = null,
        NativeReconnectorOptions? options = null,
        ConnectionStatusRegistry? registry = null)
    {
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _onConnected = onConnected ?? throw new ArgumentNullException(nameof(onConnected));
        _logger = logger ?? NullLogger.Instance;
        _options = options ?? new NativeReconnectorOptions();
        _registry = registry;
    }

    /// <summary>The fingerprints with a running loop.</summary>
    public IReadOnlyCollection<string> Fingerprints => [.. _entries.Keys];

    /// <summary>
    /// Make the running loops match <paramref name="pins"/>. Calls are
    /// serialized; a stopped loop has ended (and closed its session) when
    /// this returns.
    /// </summary>
    public async Task SyncAsync(IEnumerable<PairedPeer> pins, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pins);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var wanted = new Dictionary<string, (PairedPeer Pin, IPEndPoint Endpoint)>(StringComparer.OrdinalIgnoreCase);
            foreach (var pin in pins)
            {
                if (TryGetDialEndpoint(pin, out var endpoint))
                {
                    wanted[pin.FingerprintHex] = (pin, endpoint);
                }
            }

            var next = new Dictionary<string, Entry>(_entries, StringComparer.OrdinalIgnoreCase);
            foreach (var (fingerprint, entry) in _entries)
            {
                if (wanted.TryGetValue(fingerprint, out var want)
                    && want.Pin.Id == entry.Pin.Id
                    && want.Endpoint.Equals(entry.Endpoint))
                {
                    continue;
                }

                next.Remove(fingerprint);
                await StopAsync(entry).ConfigureAwait(false);
            }

            foreach (var (fingerprint, want) in wanted)
            {
                if (!next.ContainsKey(fingerprint))
                {
                    next[fingerprint] = Start(want.Pin, want.Endpoint);
                }
            }

            _entries = next;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Wake every loop and start its backoff over (resume, network change, hotkey).</summary>
    public void WakeAll()
    {
        foreach (var entry in _entries.Values)
        {
            entry.Reconnector.NotifyNetworkResume();
        }
    }

    /// <summary>
    /// The endpoint a pin is dialled at, or false for a pin this host does
    /// not dial (none recorded, or one that does not parse).
    /// </summary>
    internal static bool TryGetDialEndpoint(PairedPeer pin, out IPEndPoint endpoint)
    {
        endpoint = null!;
        if (pin.DialEndpoint is not { } text
            || !IPEndPoint.TryParse(text, out var parsed)
            || parsed.Port == 0)
        {
            return false;
        }

        endpoint = parsed;
        return true;
    }

    private Entry Start(PairedPeer pin, IPEndPoint endpoint)
    {
        var host = EndpointText.Format(endpoint)!;
        var sink = _registry?.Register(host, "Native");
        var reconnector = new NativeReconnector(
            host,
            ct => _connect(pin, endpoint, ct),
            _onConnected,
            _logger,
            _options with { Status = sink });
        reconnector.Start();
        return new Entry(pin, endpoint, reconnector, sink);
    }

    private async Task StopAsync(Entry entry)
    {
        await entry.Reconnector.DisposeAsync().ConfigureAwait(false);
        if (entry.Sink is not null)
        {
            _registry?.Unregister(entry.Sink);
        }
    }

    /// <summary>Stops every loop and waits for them to end.</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                await StopAsync(entry).ConfigureAwait(false);
            }

            _entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record Entry(PairedPeer Pin, IPEndPoint Endpoint, NativeReconnector Reconnector, ILinkStatusSink? Sink);
}
