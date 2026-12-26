using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Parameters needed to operate one legacy peer connection.
/// </summary>
/// <param name="ClipboardPulls">Shared by all sessions of the Service; null
/// leaves clipboard announcements of the peer unanswered.</param>
/// <param name="RemoteClipboardPort">The peer's clipboard port when it is not
/// the one below its control port, where MWB has it.</param>
public sealed record LegacyPeerContext(
    MachineId SelfId,
    string SelfMachineName,
    string SecurityCode,
    IOtakKvmClock Clock,
    MwbCompat Compat = MwbCompat.Garage,
    bool SendKeepAlive = false,
    Func<System.Net.IPAddress, bool>? InboundIpValidator = null,
    LegacyLiveness? Liveness = null,
    LegacyClipboardPulls? ClipboardPulls = null,
    int? RemoteClipboardPort = null);

/// <summary>
/// <see cref="IPeer"/> implementation that wraps a single established TCP
/// connection to an MWB or otak-kvm legacy peer. Performs the handshake on
/// construction via <see cref="EstablishAsync"/>, then pumps frames in the
/// background until disposed or the peer drops.
/// </summary>
/// <remarks>
/// Reconnection is <b>not</b> handled here — the peer transitions to
/// <see cref="PeerState.Lost"/> and closes. Higher-level code (future
/// LegacyReconnector, M4) is responsible for re-invoking
/// <see cref="EstablishAsync"/> with a fresh TCP connection.
/// </remarks>
public sealed class LegacyPeer : IPeer
{
    private readonly TcpClient _tcp;
    private readonly MwbSecureStreams _streams;
    private readonly LegacyFrameReader _reader;
    private readonly LegacyFrameWriter _writer;
    private readonly Channel<InputEvent> _incoming;
    private readonly PeerSendQueue _outgoing = new(SendQueueCapacity);
    private readonly CancellationTokenSource _cts;
    private readonly LegacyPeerContext _context;
    private readonly LegacyLiveness _liveness;
    private readonly LegacyLivenessWatchdog _watchdog;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly ILogger _logger;
    private readonly LegacyClipboardReassembler _clipboardReassembler = new();
    private readonly LegacyImageChannel _imageChannel;
    private readonly LegacySwitchTrace _switchTrace = new();
    private Task? _readPump;
    private Task? _writePump;
    private Task? _keepAlivePump;
    private Task? _livenessPump;
    private PeerState _state = PeerState.Discovered;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    // Deadline of the write in progress; only touched under _writeGate.
    private readonly CancellationTokenSource _writeDeadline;
    private int _ended;
    private Task? _disposeTask;

    private static readonly TimeSpan PumpShutdownTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Events waiting to be written before mouse moves start to merge
    /// (<see cref="PeerSendQueue"/>): about a quarter second of 1 kHz
    /// pointer motion.
    /// </summary>
    internal const int SendQueueCapacity = 256;

    /// <summary>
    /// Send a Heartbeat every <see cref="KeepAliveInterval"/> so MWB does
    /// not drop the connection, and so we notice the peer going dark
    /// faster than a full TCP keepalive would.
    /// </summary>
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(5);

    private LegacyPeer(
        TcpClient tcp,
        MwbSecureStreams streams,
        MachineId remoteId,
        string remoteName,
        LegacyPeerContext context,
        PeerDirection direction,
        ILogger? logger)
    {
        _tcp = tcp;
        _streams = streams;
        _context = context;
        _logger = logger ?? NullLogger.Instance;
        Direction = direction;
        RemoteEndpoint = TryFormatRemoteEndpoint(tcp);

        // Stream state from the handshake must be preserved: CBC chaining and
        // record numbers depend on it. Do not set up new streams here.
        _reader = new LegacyFrameReader(streams.DecryptStream, streams.Magic);
        _writer = new LegacyFrameWriter(streams.EncryptStream, streams.Magic);

        _incoming = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,

            // The read pump, and a pull that brings an image.
            SingleWriter = false,
        });

        _cts = new CancellationTokenSource();
        _writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _liveness = context.Liveness ?? LegacyLiveness.Default;
        _watchdog = new LegacyLivenessWatchdog(_liveness, TimeSpan.Zero);

        Id = remoteId;
        DisplayName = remoteName;
        ClipboardRoute = TryFindClipboardPort(tcp, direction, context.RemoteClipboardPort) is { } clipboardPort
            ? new LegacyClipboardRoute(
                clipboardPort, new LegacyPeerLite(context.SelfId, context.SelfMachineName, context.SecurityCode, streams.Compat))
            : null;
        _imageChannel = new LegacyImageChannel(remoteId, ClipboardRoute, context.Clock, _logger, _cts.Token);

        var refused = LegacyTcpProbes.Apply(tcp.Client);
        if (refused.Count > 0)
        {
            _logger.LogDebug(
                "Peer {PeerId} ({Kind}) keeps the TCP defaults for {Options}; the OS refused them",
                Id, PeerKind.Legacy, string.Join(",", refused));
        }
    }

    /// <summary>
    /// The peer's clipboard port, with the code and scheme of this session;
    /// null when the connection died before its address could be read.
    /// </summary>
    public LegacyClipboardRoute? ClipboardRoute { get; }

    /// <summary>The connection's socket, for tests that check its options.</summary>
    internal Socket Socket => _tcp.Client;

    /// <summary>
    /// Whether the peer's heartbeats count as steady yet, so the idle
    /// timeout applies; for tests that must not guess when that happens.
    /// </summary>
    internal bool HeartbeatsSteady => _watchdog.Check(Elapsed).Steady;

    private TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startedAt);

    public MachineId Id { get; }

    public string DisplayName { get; }

    public string? RemoteEndpoint { get; }

    public PeerDirection Direction { get; }

    public PeerKind Kind => PeerKind.Legacy;

    /// <summary>Encryption scheme this connection speaks (configured when dialled, detected when accepted).</summary>
    public MwbCompat Compat => _streams.Compat;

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
                "Peer {PeerId} ({Kind}) state {From} -> {To}", Id, PeerKind.Legacy, previous, value);
            StateChanged?.Invoke(this, value);

            // Terminal state — let anything awaiting Incoming.Completion
            // wake up even if the read pump is still blocked in a kernel
            // socket read that hasn't observed the TCP FIN yet.
            if (value == PeerState.Lost)
            {
                _incoming.Writer.TryComplete();
            }
        }
    }

    public event Action<IPeer, PeerState>? StateChanged;

    public ChannelReader<InputEvent> Incoming => _incoming.Reader;

    /// <summary>
    /// Non-blocking socket liveness poll. Returns false if the TCP
    /// connection has already been FIN'd/RST'd by the remote end and the
    /// read pump just hasn't woken up yet (common under heavy CPU load
    /// on Windows, where a blocked <c>ReadAsync</c> can lag the kernel
    /// signal by seconds). Supervisors like <see cref="LegacyReconnector"/>
    /// use this to force a re-dial instead of waiting for the pump.
    /// </summary>
    public bool IsTcpConnected
    {
        get
        {
            try
            {
                var sock = _tcp.Client;
                if (!sock.Connected)
                {
                    return false;
                }

                // Poll: a readable socket with zero bytes available means
                // the peer closed its write side (sent FIN).
                if (sock.Poll(0, System.Net.Sockets.SelectMode.SelectRead))
                {
                    return sock.Available > 0;
                }

                return true;
            }
            catch (ObjectDisposedException) { return false; }
            catch (System.Net.Sockets.SocketException) { return false; }
        }
    }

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
                    Id, PeerKind.Legacy, SendQueueCapacity);
                break;
        }

        return ValueTask.CompletedTask;
    }

    public Task ReconnectAsync(CancellationToken ct)
    {
        // A single connection can't reconnect itself; the transport layer
        // disposes this peer and constructs a fresh one via EstablishAsync.
        throw new NotSupportedException(
            "LegacyPeer does not manage its own reconnect; dispose and re-establish.");
    }

    /// <summary>
    /// Dial a legacy peer, run the client-side handshake, and return a
    /// ready-to-use <see cref="LegacyPeer"/>. On any failure (connect,
    /// handshake, IO) the underlying TCP is closed and the method throws.
    /// </summary>
    public static async Task<LegacyPeer> ConnectAsync(
        string host,
        int controlPort,
        LegacyPeerContext context,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(host);

        var tcp = NewClientSocket();
        try
        {
            await tcp.ConnectAsync(host, controlPort, ct).ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        return await HandshakeAsClientAsync(tcp, host, context, logger, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A client socket with the options every legacy dial uses. Without an
    /// address family the socket picks one per resolved address, as
    /// <see cref="TcpClient()"/> does.
    /// </summary>
    internal static TcpClient NewClientSocket(AddressFamily? family = null)
    {
        var tcp = family is { } f ? new TcpClient(f) : new TcpClient();
        tcp.NoDelay = true;
        tcp.SendTimeout = 500;
        return tcp;
    }

    /// <summary>
    /// Run the client-side handshake over a TCP connection that is already
    /// up and return the started peer. Takes ownership of
    /// <paramref name="tcp"/>: it is closed when the handshake fails.
    /// Kept apart from the TCP connect so the reconnector can tell an
    /// unreachable address from a peer that answered but refused us.
    /// </summary>
    internal static async Task<LegacyPeer> HandshakeAsClientAsync(
        TcpClient tcp,
        string hostLabel,
        LegacyPeerContext context,
        ILogger? logger,
        CancellationToken ct)
    {
        try
        {
            var streams = await MwbSecureStreams.OpenAsync(
                tcp.GetStream(), context.SecurityCode, context.Compat, LegacyHandshake.Channel, ct).ConfigureAwait(false);
            HandshakeResult result;
            try
            {
                result = await LegacyHandshake.PerformAsync(
                    streams, context.SelfId, context.SelfMachineName, PeerDirection.Outbound, ct).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAfterFailedHandshakeAsync(streams).ConfigureAwait(false);
                throw;
            }

            if (result.Outcome != HandshakeOutcome.Ok)
            {
                await DisposeAfterFailedHandshakeAsync(streams).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Legacy handshake failed ({result.Outcome}): {result.ErrorDetail}");
            }

            var peer = new LegacyPeer(
                tcp, streams, result.RemoteId, result.RemoteName ?? hostLabel, context, PeerDirection.Outbound, logger);
            peer.Start();
            return peer;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Wrap an already-connected and handshake-complete TCP socket, reusing
    /// the same encrypt/decrypt streams that performed the handshake (so
    /// the cipher state stays in sync with the peer). Used by the server side
    /// after <see cref="LegacyHandshake.PerformAsync"/> has run. The
    /// peer owns <paramref name="tcp"/> and <paramref name="streams"/> from
    /// here on; dispose the peer, not them.
    /// </summary>
    public static LegacyPeer FromEstablishedConnection(
        TcpClient tcp,
        MwbSecureStreams streams,
        MachineId remoteId,
        string remoteName,
        LegacyPeerContext context,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tcp);
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(context);

        var peer = new LegacyPeer(
            tcp, streams, remoteId, remoteName, context, PeerDirection.Inbound, logger);
        peer.Start();
        return peer;
    }

    // The handshake failure is what the caller must see; the final-block
    // flush on a socket the peer already closed adds nothing.
    private static async Task DisposeAfterFailedHandshakeAsync(MwbSecureStreams streams)
    {
        try
        {
            await streams.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Security.Cryptography.CryptographicException)
        {
        }
    }

    private static string? TryFormatRemoteEndpoint(TcpClient tcp)
    {
        try
        {
            return EndpointText.Format(tcp.Client?.RemoteEndPoint);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            // Diagnostics only: a socket that died before the first read has no endpoint.
            return null;
        }
    }

    /// <summary>
    /// Where the peer listens for clipboard transfers. MWB uses the port below
    /// its control port, and every machine of a pool uses the same pair: for a
    /// session the peer dialled, ours says what the peer's is.
    /// </summary>
    private static IPEndPoint? TryFindClipboardPort(TcpClient tcp, PeerDirection direction, int? configured)
    {
        try
        {
            if (tcp.Client?.RemoteEndPoint is not IPEndPoint remote || tcp.Client.LocalEndPoint is not IPEndPoint local)
            {
                return null;
            }

            var control = direction == PeerDirection.Outbound ? remote.Port : local.Port;
            var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
            return new IPEndPoint(address, configured ?? control - 1);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // The socket died before the first read; so does the session.
            return null;
        }
    }

    private void Start()
    {
        State = PeerState.Connected;
        _readPump = Task.Run(() => RunReadPumpAsync(_cts.Token));
        _writePump = Task.Run(() => RunWritePumpAsync(_cts.Token));
        _livenessPump = Task.Run(() => RunLivenessPumpAsync(_cts.Token));
        if (_context.SendKeepAlive)
        {
            _keepAlivePump = Task.Run(() => RunKeepAliveAsync(_cts.Token));
            // MWB expects a Hello broadcast right after handshake — without it
            // the remote machine-pool never learns our friendly name.
            _ = Task.Run(() => SendControlPacketAsync(LegacyPackageType.Hello, _cts.Token));
        }
    }

    private async Task RunKeepAliveAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(KeepAliveInterval, ct).ConfigureAwait(false);
                await SendControlPacketAsync(LegacyPackageType.Heartbeat, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown
        }
        catch (Exception ex)
        {
            ReportPumpFailure("KeepAlive", ex);
        }
    }

    private async Task SendControlPacketAsync(LegacyPackageType type, CancellationToken ct)
    {
        var packet = new LegacyDATA
        {
            Type = type,
            Id = LegacyPacketIds.Next(),
            Src = _context.SelfId.Value,
            Des = 0, // ID.ALL — broadcast
        };
        packet.WriteMachineName(_context.SelfMachineName);

        try
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var deadline = StartWriteDeadline();
                await WriteTracedAsync(packet, deadline).ConfigureAwait(false);
                await _writer.FlushAsync(deadline).ConfigureAwait(false);
                EndWriteDeadline();
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown
        }
        catch (OperationCanceledException)
        {
            EndAfterWriteTimeout("KeepAlive");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                KvmLogEvents.ControlPacketSendFailed,
                ex, "Peer {PeerId} ({Kind}) failed to send control packet {PacketType}",
                Id, PeerKind.Legacy, type);
        }
    }

    /// <summary>
    /// Ends the session once the <see cref="LegacyLivenessWatchdog"/> says
    /// it has been silent for too long.
    /// </summary>
    private async Task RunLivenessPumpAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var check = _watchdog.Check(Elapsed);
                if (check.Expired)
                {
                    if (TryClaimEnd(LegacyEndReason.IdleTimeout))
                    {
                        _logger.LogWarning(
                            KvmLogEvents.PumpFailed,
                            "Peer {PeerId} ({Kind}) {Pump} pump gave up ({Reason}): nothing received for {SilenceMs} ms "
                                + "(limit {LimitMs} ms, steady heartbeats {Steady}); closing",
                            Id, PeerKind.Legacy, "Liveness", LegacyEndReason.IdleTimeout,
                            (long)check.Silence.TotalMilliseconds, (long)check.Limit!.Value.TotalMilliseconds, check.Steady);
                    }

                    Abort();
                    return;
                }

                await Task.Delay(check.CheckAgainIn, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown
        }
    }

    // Callers hold _writeGate. A write that misses the deadline is cancelled
    // and ends the session (EndAfterWriteTimeout), so the source is never
    // reused after it fired.
    private CancellationToken StartWriteDeadline()
    {
        _writeDeadline.CancelAfter(_liveness.WriteTimeout);
        return _writeDeadline.Token;
    }

    private void EndWriteDeadline() => _writeDeadline.TryReset();

    private void EndAfterWriteTimeout(string pump)
    {
        if (TryClaimEnd(LegacyEndReason.WriteTimeout))
        {
            _logger.LogWarning(
                KvmLogEvents.PumpFailed,
                "Peer {PeerId} ({Kind}) {Pump} pump gave up ({Reason}): one write took over {TimeoutMs} ms; closing",
                Id, PeerKind.Legacy, pump, LegacyEndReason.WriteTimeout, (long)_liveness.WriteTimeout.TotalMilliseconds);
        }

        Abort();
    }

    /// <summary>
    /// True for the first caller only: that caller reports why the session
    /// ended, so the failures that the teardown then causes in the other
    /// pumps are not reported as the reason. The first caller also ends a
    /// running switch trace with <paramref name="reason"/> (its 1039 line
    /// comes just before the caller's own line).
    /// </summary>
    private bool TryClaimEnd(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return false;
        }

        LogSwitchTrace(_switchTrace.End(reason, Elapsed));
        return true;
    }

    /// <summary>
    /// A switch to this peer is about to be written: trace what follows for
    /// <see cref="LegacySwitchTrace.Window"/> (#6).
    /// </summary>
    private void StartSwitchTrace()
    {
        if (_switchTrace.Start(Elapsed) is { } generation)
        {
            _ = ExpireSwitchTraceAsync(generation);
        }
    }

    private async Task ExpireSwitchTraceAsync(int generation)
    {
        try
        {
            await Task.Delay(LegacySwitchTrace.Window, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Disposed: TryClaimEnd already ended the trace.
            return;
        }

        LogSwitchTrace(_switchTrace.Expire(generation, Elapsed));
    }

    private void LogSwitchTrace(LegacySwitchTraceSummary? trace)
    {
        if (trace is null)
        {
            return;
        }

        _logger.Log(
            trace.WindowEnded ? LogLevel.Information : LogLevel.Warning,
            KvmLogEvents.SwitchTrace,
            "Peer {PeerId} ({Kind}, {Direction}) after the switch to it: {Outcome} at +{ElapsedMs} ms; {Switches} switches; "
                + "sent {SentPackets} packets ({SentBytes} bytes), received {ReceivedPackets} ({ReceivedBytes} bytes): {Packets}; "
                + "per type: {Counts}",
            Id, PeerKind.Legacy, Direction, trace.Outcome, trace.ElapsedMs, trace.Switches,
            trace.SentPackets, trace.SentBytes, trace.ReceivedPackets, trace.ReceivedBytes, trace.Packets, trace.Counts);
    }

    /// <summary>
    /// Writes one packet of the session. Every write goes through here so the
    /// switch trace sees all of them. Callers hold <c>_writeGate</c>.
    /// </summary>
    private async ValueTask WriteTracedAsync(LegacyDATA packet, CancellationToken deadline)
    {
        await _writer.WriteAsync(packet, deadline).ConfigureAwait(false);
        _switchTrace.RecordSent(Elapsed, packet, Id);
    }

    /// <summary>
    /// A pump threw. The first failure is the reason the session ended
    /// (Warning); one after the session already ended is teardown (Debug).
    /// </summary>
    private void ReportPumpFailure(string pump, Exception ex)
    {
        var reason = LegacyEndReason.FromException(ex);
        if (TryClaimEnd(reason))
        {
            _logger.LogWarning(
                KvmLogEvents.PumpFailed,
                ex, "Peer {PeerId} ({Kind}) {Pump} pump failed ({Reason})",
                Id, PeerKind.Legacy, pump, reason);
        }
        else
        {
            _logger.LogDebug(
                KvmLogEvents.PumpEnded,
                ex, "Peer {PeerId} ({Kind}) {Pump} pump ended: {Reason}",
                Id, PeerKind.Legacy, pump, LegacyEndReason.AfterSessionEnded);
        }
    }

    /// <summary>
    /// Ends a session found dead while its socket still looks open: marks
    /// it lost, stops accepting events (<see cref="SendAsync"/> fails from
    /// here on instead of queueing input nobody will write) and closes the
    /// socket so a read blocked in the kernel returns.
    /// <see cref="DisposeAsync"/> still owns the rest of teardown.
    /// </summary>
    private void Abort()
    {
        State = PeerState.Lost;
        _outgoing.Complete();
        BestEffort("AbortSocket", () => _tcp.Client.Close());
    }

    private async Task RunReadPumpAsync(CancellationToken ct)
    {
        try
        {
            var errors = new PacketErrorCounter();
            var skippedPackets = 0;
            errors.MarkHandshakeCompleted();

            while (!ct.IsCancellationRequested)
            {
                var frame = await _reader.ReadAsync(ct).ConfigureAwait(false);
                switch (frame.Outcome)
                {
                    case FrameReadOutcome.EndOfStream:
                    case FrameReadOutcome.TruncatedFrame:
                        var reason = TryClaimEnd(LegacyEndReason.StreamEnded)
                            ? LegacyEndReason.StreamEnded
                            : LegacyEndReason.AfterSessionEnded;
                        _logger.Log(
                            reason == LegacyEndReason.StreamEnded ? LogLevel.Information : LogLevel.Debug,
                            KvmLogEvents.PumpEnded,
                            "Peer {PeerId} ({Kind}) {Pump} pump ended: {Reason}",
                            Id, PeerKind.Legacy, "Read", reason);
                        return;
                    case FrameReadOutcome.InvalidMagic:
                    case FrameReadOutcome.InvalidChecksum:
                        // Bytes arrived, so the peer is alive even if they are garbage.
                        _watchdog.FrameReceived(Elapsed, heartbeat: false);
                        _switchTrace.RecordInvalid(Elapsed, frame.Outcome);
                        skippedPackets++;
                        _logger.LogDebug(
                            KvmLogEvents.PacketSkipped,
                            "Peer {PeerId} ({Kind}) skipped a packet: {Outcome}",
                            Id, PeerKind.Legacy, frame.Outcome);
                        if (errors.MarkInvalidPacket())
                        {
                            if (TryClaimEnd(LegacyEndReason.InvalidPacketThreshold))
                            {
                                _logger.LogWarning(
                                    KvmLogEvents.PumpFailed,
                                    "Peer {PeerId} ({Kind}) {Pump} pump gave up ({Reason}); closing",
                                    Id, PeerKind.Legacy, "Read", LegacyEndReason.InvalidPacketThreshold);
                            }

                            return;
                        }

                        continue;
                }

                _watchdog.FrameReceived(Elapsed, IsHeartbeat(frame.Packet.Type));
                _switchTrace.RecordReceived(Elapsed, frame.Packet, _context.SelfId);
                errors.MarkValidPacket();

                var ts = _context.Clock.UnixNanosNow();

                if (frame.Packet.Type == LegacyPackageType.Clipboard)
                {
                    PullAnnounced(frame.Packet);
                    continue;
                }

                // Clipboard content is streamed as a sequence of ClipboardText
                // or ClipboardImage chunks + a ClipboardDataEnd terminator. Run
                // them through the reassembler instead of the single-packet
                // converter.
                if (frame.Packet.Type is LegacyPackageType.ClipboardText
                    or LegacyPackageType.ClipboardImage
                    or LegacyPackageType.ClipboardDataEnd)
                {
                    var clip = _clipboardReassembler.TryConsume(frame.Packet, ts);
                    if (clip is not null)
                    {
                        _context.ClipboardPulls?.ContentArrived(Id);
                        await _incoming.Writer.WriteAsync(clip, ct).ConfigureAwait(false);
                    }
                    else if (frame.Packet.Type == LegacyPackageType.ClipboardDataEnd
                        && _clipboardReassembler.LastDrop is { } drop)
                    {
                        var tooLarge = drop.Failure == MwbClipboardDecodeFailure.TooLarge;
                        _logger.LogWarning(
                            KvmLogEvents.ClipboardDropped,
                            "Clipboard {Kind} from peer {PeerId} dropped: {Direction} {Reason}, {Size} bytes "
                                + "({Failure}; {Chunks} chunks, first Src {FirstSrc:X8} Id {FirstPacketId}, "
                                + "{IdGaps} Id gaps, {ForeignSrcChunks} foreign-Src chunks, {SkippedPackets} skipped packets)",
                            drop.Kind, Id, "Inbound", tooLarge ? "TooLarge" : "Undecodable", drop.Bytes,
                            drop.Failure, drop.Chunks, drop.FirstSrc, drop.FirstPacketId,
                            drop.IdGaps, drop.ForeignSrcChunks, skippedPackets);
                    }

                    if (frame.Packet.Type == LegacyPackageType.ClipboardDataEnd)
                    {
                        skippedPackets = 0;
                    }

                    continue;
                }

                var evt = LegacyEventConverter.ToInputEvent(frame.Packet, ts);
                if (evt is null)
                {
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace(
                            "Legacy peer {PeerId} dropped unsupported packet type {PacketType}",
                            Id, frame.Packet.Type);
                    }

                    continue;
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
            ReportPumpFailure("Read", ex);
        }
        finally
        {
            State = PeerState.Lost;
            _incoming.Writer.TryComplete();
        }
    }

    /// <summary>
    /// The peer copied something it does not send by itself: an image or text
    /// over <see cref="LegacyClipboardFraming.MaxInlineBytes"/>, or files.
    /// Fetch it if it is an image.
    /// </summary>
    private void PullAnnounced(in LegacyDATA announcement)
    {
        if (announcement.Src != Id.Value)
        {
            return;
        }

        var packetId = announcement.Id;
        _context.ClipboardPulls?.Announced(Id, packetId, async superseded =>
        {
            if (await _imageChannel.PullAsync(packetId, superseded).ConfigureAwait(false) is { } image
                && !_incoming.Writer.TryWrite(image))
            {
                _imageChannel.LogPulledTooLate(image);
            }
        });
    }

    /// <summary>
    /// The packets that only say the peer is alive. MWB sends one every 1 to
    /// 5 minutes, otak-kvm every 5 s; see <see cref="LegacyLivenessWatchdog"/>.
    /// </summary>
    private static bool IsHeartbeat(LegacyPackageType type) => type is LegacyPackageType.Heartbeat
        or LegacyPackageType.HeartbeatEx
        or LegacyPackageType.HeartbeatExL2
        or LegacyPackageType.HeartbeatExL3
        or LegacyPackageType.Awake;

    private async Task RunWritePumpAsync(CancellationToken ct)
    {
        try
        {
            while (await _outgoing.DequeueAsync(ct).ConfigureAwait(false) is { } evt)
            {
                // MWB has no packet for it (FromInputEvent drops it below);
                // it marks where the switch trace starts.
                if (evt is MachineFocusEvent focus && focus.Target == Id)
                {
                    StartSwitchTrace();
                }

                if (evt is ClipboardTextEvent or ClipboardImageEvent)
                {
                    await SendClipboardAsync(evt, ct).ConfigureAwait(false);
                    continue;
                }

                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var id = LegacyPacketIds.Next();
                    var packet = LegacyEventConverter.FromInputEvent(evt, _context.SelfMachineName, id);
                    if (packet is null)
                    {
                        continue;
                    }

                    await WriteTracedAsync(packet.Value, StartWriteDeadline()).ConfigureAwait(false);
                    EndWriteDeadline();
                }
                finally
                {
                    _writeGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Graceful dispose.
        }
        catch (OperationCanceledException)
        {
            EndAfterWriteTimeout("Write");
        }
        catch (Exception ex)
        {
            ReportPumpFailure("Write", ex);
            State = PeerState.Lost;
        }
    }

    /// <summary>
    /// Sends clipboard content the way MWB does: up to
    /// <see cref="LegacyClipboardFraming.MaxInlineBytes"/> on this connection,
    /// a larger image over the peer's clipboard port without holding up input.
    /// </summary>
    private async Task SendClipboardAsync(InputEvent content, CancellationToken ct)
    {
        IReadOnlyList<LegacyDATA> packets;
        if (content is ClipboardImageEvent image)
        {
            if (image.Data.Length > LegacyClipboardFraming.MaxInlineBytes)
            {
                _imageChannel.Push(image.Data);
                return;
            }

            packets = LegacyClipboardFraming.EncodeImage(
                image.Data.Span, _context.SelfId, image.Target, LegacyPacketIds.Next);
        }
        else
        {
            var text = ((ClipboardTextEvent)content).Text;
            packets = LegacyClipboardFraming.Encode(text, _context.SelfId, content.Target, LegacyPacketIds.Next);
            if (packets.Count == 0)
            {
                _logger.LogWarning(
                    KvmLogEvents.ClipboardDropped,
                    "Clipboard text to peer {PeerId} dropped: {Direction} {Reason}, {Size} chars",
                    Id, "Outbound", "TooLarge", text.Length);
                return;
            }
        }

        _imageChannel.CancelPush();
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // One deadline per packet: a large clipboard is many packets, and
            // each one only has to make progress.
            foreach (var packet in packets)
            {
                await WriteTracedAsync(packet, StartWriteDeadline()).ConfigureAwait(false);
                EndWriteDeadline();
            }

            await _writer.FlushAsync(StartWriteDeadline()).ConfigureAwait(false);
            EndWriteDeadline();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Idempotent, best-effort teardown. Safe to call concurrently (the
    /// reconnector's drop detector and its <c>finally</c> can race) and
    /// safe to call on a socket that was reset by the remote end: every
    /// step swallows its own failure so callers always regain control.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = Interlocked.CompareExchange(ref _disposeTask, mine.Task, null);
        if (existing is not null)
        {
            return new ValueTask(existing);
        }

        _ = DisposeCoreAsync(mine);
        return new ValueTask(mine.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource done)
    {
        try
        {
            // Claimed first, so a pump that fails because of the teardown
            // below logs at Debug instead of reporting it as the reason.
            if (TryClaimEnd(LegacyEndReason.Disposed))
            {
                _logger.LogDebug(
                    KvmLogEvents.PumpEnded,
                    "Peer {PeerId} ({Kind}) {Pump} pump ended: {Reason}",
                    Id, PeerKind.Legacy, "Session", LegacyEndReason.Disposed);
            }

            BestEffort("CancelPumps", () => _cts.Cancel());
            _outgoing.Complete();

            // A pump wedged in a kernel read/write on a dead socket must not
            // hold teardown hostage: give the pumps a bounded window, then
            // close the socket to unblock them.
            if (!await AwaitPumpsAsync(PumpShutdownTimeout).ConfigureAwait(false))
            {
                BestEffort("CloseSocketToUnblockPumps", () => _tcp.Dispose());
                await AwaitPumpsAsync(PumpShutdownTimeout).ConfigureAwait(false);
            }

            // Flushing the final CBC block writes to the socket, which throws
            // when the remote reset the connection — nothing to deliver then.
            await BestEffortAsync("DisposeSecureStreams", () => _streams.DisposeAsync()).ConfigureAwait(false);
            BestEffort("DisposeSocket", () => _tcp.Dispose());
            BestEffort("DisposeWriteGate", () => _writeGate.Dispose());
            BestEffort("DisposeWriteDeadline", () => _writeDeadline.Dispose());
            BestEffort("DisposeCancellation", () => _cts.Dispose());
        }
        finally
        {
            done.TrySetResult();
        }
    }

    private async Task<bool> AwaitPumpsAsync(TimeSpan timeout)
    {
        var pumps = new[] { _readPump, _writePump, _keepAlivePump, _livenessPump }
            .Where(t => t is not null)
            .Select(t => t!)
            .ToArray();
        try
        {
            await Task.WhenAll(pumps).WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.LogDebug(
                KvmLogEvents.PeerTeardownStepFailed,
                "Peer {PeerId} ({Kind}) teardown step {Step} timed out after {TimeoutMs} ms",
                Id, PeerKind.Legacy, "AwaitPumps", (long)timeout.TotalMilliseconds);
            return false;
        }
        catch
        {
            // Pump faults are already logged by the pumps themselves.
            return true;
        }
    }

    private void BestEffort(string stepName, Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                KvmLogEvents.PeerTeardownStepFailed,
                ex, "Peer {PeerId} ({Kind}) teardown step {Step} failed", Id, PeerKind.Legacy, stepName);
        }
    }

    private async Task BestEffortAsync(string stepName, Func<ValueTask> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                KvmLogEvents.PeerTeardownStepFailed,
                ex, "Peer {PeerId} ({Kind}) teardown step {Step} failed", Id, PeerKind.Legacy, stepName);
        }
    }
}
