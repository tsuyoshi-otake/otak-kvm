#pragma warning disable CA2252   // System.Net.Quic is marked Preview in net10.0 RC

using System.Net.Quic;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Codec;

namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// <see cref="IPeer"/> implementation wrapping a single established QUIC
/// connection. One bidirectional stream carries <see cref="InputEvent"/>
/// envelopes in both directions; additional streams are reserved for
/// clipboard and matrix-state transfers (M5-next).
/// </summary>
public sealed class QuicPeer : IPeer
{
    private readonly QuicConnection _connection;
    private readonly QuicStream _stream;
    private readonly Channel<InputEvent> _incoming;
    private readonly PeerSendQueue _outgoing = new(SendQueueCapacity);
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private readonly Action<string> _onUnknownType;
    private readonly CancellationToken _unpinned;
    private CancellationTokenRegistration _unpinnedRegistration;
    private Task? _readPump;
    private Task? _writePump;
    private PeerState _state = PeerState.Discovered;

    // 1 once the session has ended: a pump stopped or DisposeAsync ran. The
    // first pump failure is the reason it ended (Warning); later ones are
    // consequences (Debug).
    private int _ended;
    private int _unknownTypeReported;

    private QuicPeer(
        QuicConnection connection,
        QuicStream stream,
        MachineId remoteId,
        string remoteName,
        ILogger? logger,
        PeerDirection direction,
        CancellationToken unpinned)
    {
        _connection = connection;
        _stream = stream;
        _logger = logger ?? NullLogger.Instance;
        Id = remoteId;
        DisplayName = remoteName;
        Direction = direction;
        RemoteEndpoint = TryFormatRemoteEndpoint(connection);
        _onUnknownType = ReportUnknownType;
        _unpinned = unpinned;

        _incoming = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
    }

    /// <summary>
    /// Events waiting to be written before mouse moves start to merge
    /// (<see cref="PeerSendQueue"/>), the same as a legacy session.
    /// </summary>
    internal const int SendQueueCapacity = 256;

    public MachineId Id { get; }

    public string DisplayName { get; }

    public PeerKind Kind => PeerKind.Native;

    public string? RemoteEndpoint { get; }

    public PeerDirection Direction { get; }

    public PeerState State
    {
        get => _state;
        private set
        {
            if (_state == value)
            {
                return;
            }

            var previous = _state;
            _state = value;
            _logger.LogDebug(
                KvmLogEvents.PeerStateChanged,
                "Peer {PeerId} ({Kind}) state {From} -> {To}",
                Id, PeerKind.Native, previous, value);
            StateChanged?.Invoke(this, value);
        }
    }

    public event Action<IPeer, PeerState>? StateChanged;

    public ChannelReader<InputEvent> Incoming => _incoming.Reader;

    /// <summary>
    /// Queues <paramref name="evt"/> for the write pump and returns without
    /// waiting for the stream, even when QUIC flow control holds the writes.
    /// </summary>
    public ValueTask SendAsync(InputEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(ct);
        }

        switch (_outgoing.Enqueue(evt))
        {
            case SendQueueResult.Closed:
                return ValueTask.FromException(new ChannelClosedException());
            case SendQueueResult.OverflowStarted:
                _logger.LogWarning(
                    KvmLogEvents.SendQueueBackedUp,
                    "Peer {PeerId} ({Kind}) has {Capacity} events waiting to be written; merging mouse moves until half of them are sent",
                    Id, PeerKind.Native, SendQueueCapacity);
                break;
        }

        return ValueTask.CompletedTask;
    }

    public Task ReconnectAsync(CancellationToken ct) =>
        throw new NotSupportedException(
            "QuicPeer does not self-reconnect; NativeReconnector disposes it and redials.");

    /// <summary>
    /// Wire up an already-connected <see cref="QuicConnection"/> + bidirectional
    /// stream as a peer. Starts the read + write pumps; callers receive the
    /// peer via a transport-owned channel.
    /// </summary>
    /// <param name="unpinned">
    /// Cancelled when the pairing that authenticated the remote certificate
    /// is removed (<see cref="Pairing.PeerCertificateStore.TryGetPinned"/>);
    /// the session then ends (#27).
    /// </param>
    public static QuicPeer FromEstablishedConnection(
        QuicConnection connection,
        QuicStream stream,
        MachineId remoteId,
        string remoteName,
        ILogger? logger = null,
        PeerDirection direction = PeerDirection.Unknown,
        CancellationToken unpinned = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stream);

        var peer = new QuicPeer(connection, stream, remoteId, remoteName, logger, direction, unpinned);
        peer.Start();
        return peer;
    }

    private static string? TryFormatRemoteEndpoint(QuicConnection connection)
    {
        try
        {
            return EndpointText.Format(connection.RemoteEndPoint);
        }
        catch (ObjectDisposedException)
        {
            // Diagnostics only: a connection torn down before the first read has no endpoint.
            return null;
        }
    }

    private void Start()
    {
        State = PeerState.Connected;
        _readPump = Task.Run(() => RunReadPumpAsync(_cts.Token));
        _writePump = Task.Run(() => RunWritePumpAsync(_cts.Token));

        // Runs at once when the pin is already gone.
        _unpinnedRegistration = _unpinned.Register(static state => ((QuicPeer)state!).EndBecauseUnpinned(), this);
    }

    // Either pump stopping ends the session once (#30): the other pump is
    // stopped, Incoming completes (the bridge detaches the peer on that) and
    // the state becomes Lost.
    private async Task RunReadPumpAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var evt = await NativeEventCodec.DecodeAsync(
                    _stream, NativeEventCodec.MaxFrameBytes, _onUnknownType, ct).ConfigureAwait(false);
                if (evt is null)
                {
                    TryClaimEnd();
                    return;
                }

                await _incoming.Writer.WriteAsync(evt, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The session ended elsewhere (write pump or dispose).
        }
        catch (Exception ex)
        {
            ReportPumpFailure("Read", ex);
        }
        finally
        {
            State = PeerState.Lost;
            _incoming.Writer.TryComplete();
            EndSession();
        }
    }

    private async Task RunWritePumpAsync(CancellationToken ct)
    {
        try
        {
            while (await _outgoing.DequeueAsync(ct).ConfigureAwait(false) is { } evt)
            {
                var bytes = NativeEventCodec.Encode(evt);
                await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The session ended elsewhere (read pump or dispose).
        }
        catch (Exception ex)
        {
            ReportPumpFailure("Write", ex);
        }
        finally
        {
            EndSession();
        }
    }

    private bool TryClaimEnd() => Interlocked.Exchange(ref _ended, 1) == 0;

    private void ReportPumpFailure(string pump, Exception ex)
    {
        if (TryClaimEnd())
        {
            _logger.LogWarning(
                KvmLogEvents.PumpFailed,
                ex, "Peer {PeerId} ({Kind}) {Pump} pump failed ({Reason})",
                Id, PeerKind.Native, pump, "Exception");
        }
        else
        {
            _logger.LogDebug(
                KvmLogEvents.PumpEnded,
                ex, "Peer {PeerId} ({Kind}) {Pump} pump ended ({Reason})",
                Id, PeerKind.Native, pump, "AfterSessionEnded");
        }
    }

    // Stops both pumps; safe to call any number of times, from either pump.
    private void EndSession()
    {
        TryClaimEnd();
        _outgoing.Complete();
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }
    }

    private void EndBecauseUnpinned()
    {
        if (TryClaimEnd())
        {
            _logger.LogInformation(
                KvmLogEvents.PumpEnded,
                "Peer {PeerId} ({Kind}) {Pump} pump ended ({Reason})",
                Id, PeerKind.Native, "Session", "PairingRemoved");
        }

        EndSession();
    }

    // A newer peer may send an event this build does not know: skip it and
    // keep the session, saying so once.
    private void ReportUnknownType(string type)
    {
        if (Interlocked.Exchange(ref _unknownTypeReported, 1) != 0)
        {
            return;
        }

        _logger.LogWarning(
            KvmLogEvents.UnknownEventSkipped,
            "Peer {PeerId} ({Kind}) sent an event type this build does not know ({Type}); skipping it and any later unknown ones",
            Id, PeerKind.Native, type.Length > MaxLoggedTypeLength ? type[..MaxLoggedTypeLength] : type);
    }

    private const int MaxLoggedTypeLength = 64;

    public async ValueTask DisposeAsync()
    {
        // A pump failing because of the dispose is not why the session ended.
        _unpinnedRegistration.Dispose();
        EndSession();

        if (_readPump is not null)
        {
            try { await _readPump.ConfigureAwait(false); } catch { /* already logged */ }
        }

        if (_writePump is not null)
        {
            try { await _writePump.ConfigureAwait(false); } catch { /* already logged */ }
        }

        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch { /* already cancelled */ }

        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        catch { /* already cancelled */ }

        _cts.Dispose();
    }
}
