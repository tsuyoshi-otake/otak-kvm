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
    private Task? _readPump;
    private Task? _writePump;
    private PeerState _state = PeerState.Discovered;

    private QuicPeer(
        QuicConnection connection,
        QuicStream stream,
        MachineId remoteId,
        string remoteName,
        ILogger? logger,
        PeerDirection direction)
    {
        _connection = connection;
        _stream = stream;
        _logger = logger ?? NullLogger.Instance;
        Id = remoteId;
        DisplayName = remoteName;
        Direction = direction;
        RemoteEndpoint = TryFormatRemoteEndpoint(connection);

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
            "QuicPeer does not self-reconnect; the transport layer disposes and redials.");

    /// <summary>
    /// Wire up an already-connected <see cref="QuicConnection"/> + bidirectional
    /// stream as a peer. Starts the read + write pumps; callers receive the
    /// peer via a transport-owned channel.
    /// </summary>
    public static QuicPeer FromEstablishedConnection(
        QuicConnection connection,
        QuicStream stream,
        MachineId remoteId,
        string remoteName,
        ILogger? logger = null,
        PeerDirection direction = PeerDirection.Unknown)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stream);

        var peer = new QuicPeer(connection, stream, remoteId, remoteName, logger, direction);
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
    }

    private async Task RunReadPumpAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var evt = await NativeEventCodec.DecodeAsync(_stream, ct).ConfigureAwait(false);
                if (evt is null)
                {
                    return;
                }

                await _incoming.Writer.WriteAsync(evt, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Graceful dispose.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.PumpFailed,
                ex, "Peer {PeerId} ({Kind}) {Pump} pump failed ({Reason})",
                Id, PeerKind.Native, "Read", "Exception");
        }
        finally
        {
            State = PeerState.Lost;
            _incoming.Writer.TryComplete();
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
            // Graceful dispose.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.PumpFailed,
                ex, "Peer {PeerId} ({Kind}) {Pump} pump failed ({Reason})",
                Id, PeerKind.Native, "Write", "Exception");
            State = PeerState.Lost;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        _outgoing.Complete();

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
