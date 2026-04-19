using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Parameters needed to operate one legacy peer connection.
/// </summary>
public sealed record LegacyPeerContext(
    MachineId SelfId,
    string SelfMachineName,
    string SecurityCode,
    IOtakKvmClock Clock,
    MwbCompat Compat = MwbCompat.Garage,
    bool SendKeepAlive = false,
    Func<System.Net.IPAddress, bool>? InboundIpValidator = null);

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
    private readonly MwbCipher _cipher;
    private readonly Stream _encryptStream;
    private readonly Stream _decryptStream;
    private readonly LegacyFrameReader _reader;
    private readonly LegacyFrameWriter _writer;
    private readonly Channel<InputEvent> _incoming;
    private readonly Channel<InputEvent> _outgoing;
    private readonly CancellationTokenSource _cts;
    private readonly LegacyPeerContext _context;
    private readonly ILogger _logger;
    private readonly LegacyClipboardReassembler _clipboardReassembler = new();
    private Task? _readPump;
    private Task? _writePump;
    private Task? _keepAlivePump;
    private PeerState _state = PeerState.Discovered;
    private int _outgoingSeq;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>
    /// Send a Heartbeat every <see cref="KeepAliveInterval"/> so MWB does
    /// not drop the connection, and so we notice the peer going dark
    /// faster than a full TCP keepalive would.
    /// </summary>
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(5);

    private LegacyPeer(
        TcpClient tcp,
        MwbCipher cipher,
        Stream encryptStream,
        Stream decryptStream,
        uint magicNumber,
        MachineId remoteId,
        string remoteName,
        LegacyPeerContext context,
        ILogger? logger)
    {
        _tcp = tcp;
        _cipher = cipher;
        _context = context;
        _logger = logger ?? NullLogger.Instance;

        // CryptoStream state from the handshake must be preserved — CBC
        // chaining depends on it. Do not create fresh wrappers here.
        _encryptStream = encryptStream;
        _decryptStream = decryptStream;
        _reader = new LegacyFrameReader(_decryptStream, magicNumber);
        _writer = new LegacyFrameWriter(_encryptStream, magicNumber);

        _incoming = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        _outgoing = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        _cts = new CancellationTokenSource();

        Id = remoteId;
        DisplayName = remoteName;
    }

    public MachineId Id { get; }

    public string DisplayName { get; }

    public PeerKind Kind => PeerKind.Legacy;

    public PeerState State
    {
        get => _state;
        private set
        {
            if (_state == value)
            {
                return;
            }

            _state = value;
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
        return _outgoing.Writer.WriteAsync(evt, ct);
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

        var tcp = new TcpClient
        {
            NoDelay = true,
            SendTimeout = 500,
        };
        try
        {
            await tcp.ConnectAsync(host, controlPort, ct).ConfigureAwait(false);

            var cipher = MwbCipher.FromSecurityCode(context.SecurityCode, context.Compat);
            var magic = MwbMagicNumber.Compute(context.SecurityCode, context.Compat);
            var networkStream = tcp.GetStream();
            var encStream = cipher.CreateEncryptingStream(networkStream);
            var decStream = cipher.CreateDecryptingStream(networkStream);
            await MwbIvPriming.PrimeAsync(encStream, decStream, ct).ConfigureAwait(false);
            var reader = new LegacyFrameReader(decStream, magic);
            var writer = new LegacyFrameWriter(encStream, magic);

            var result = await LegacyHandshake.PerformClientAsync(
                reader, writer, context.SelfId, context.SelfMachineName, ct).ConfigureAwait(false);

            if (result.Outcome != HandshakeOutcome.Ok)
            {
                await encStream.DisposeAsync().ConfigureAwait(false);
                await decStream.DisposeAsync().ConfigureAwait(false);
                cipher.Dispose();
                throw new InvalidOperationException(
                    $"Legacy handshake failed ({result.Outcome}): {result.ErrorDetail}");
            }

            var peer = new LegacyPeer(
                tcp, cipher, encStream, decStream, magic,
                result.RemoteId, result.RemoteName ?? host, context, logger);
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
    /// the CBC state stays in sync with the peer). Used by the server side
    /// after <see cref="LegacyHandshake.PerformServerAsync"/> has run.
    /// </summary>
    public static LegacyPeer FromEstablishedConnection(
        TcpClient tcp,
        MwbCipher cipher,
        Stream encryptStream,
        Stream decryptStream,
        uint magic,
        MachineId remoteId,
        string remoteName,
        LegacyPeerContext context,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tcp);
        ArgumentNullException.ThrowIfNull(cipher);
        ArgumentNullException.ThrowIfNull(context);

        var peer = new LegacyPeer(
            tcp, cipher, encryptStream, decryptStream, magic, remoteId, remoteName, context, logger);
        peer.Start();
        return peer;
    }

    private void Start()
    {
        State = PeerState.Connected;
        _readPump = Task.Run(() => RunReadPumpAsync(_cts.Token));
        _writePump = Task.Run(() => RunWritePumpAsync(_cts.Token));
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
            _logger.LogDebug(ex, "Legacy keep-alive pump for peer {Id} stopped", Id);
        }
    }

    private async Task SendControlPacketAsync(LegacyPackageType type, CancellationToken ct)
    {
        var packet = new LegacyDATA
        {
            Type = type,
            Id = 0,
            Src = _context.SelfId.Value,
            Des = 0, // ID.ALL — broadcast
        };
        packet.WriteMachineName(_context.SelfMachineName);

        try
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _writer.WriteAsync(packet, ct).ConfigureAwait(false);
                await _writer.FlushAsync(ct).ConfigureAwait(false);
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
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Legacy peer {Id} failed to send {Type}", Id, type);
        }
    }

    private async Task RunReadPumpAsync(CancellationToken ct)
    {
        try
        {
            var errors = new PacketErrorCounter();
            errors.MarkHandshakeCompleted();

            while (!ct.IsCancellationRequested)
            {
                var frame = await _reader.ReadAsync(ct).ConfigureAwait(false);
                switch (frame.Outcome)
                {
                    case FrameReadOutcome.EndOfStream:
                    case FrameReadOutcome.TruncatedFrame:
                        _logger.LogInformation("Legacy peer {Id} stream ended", Id);
                        return;
                    case FrameReadOutcome.InvalidMagic:
                    case FrameReadOutcome.InvalidChecksum:
                        if (errors.MarkInvalidPacket())
                        {
                            _logger.LogWarning(
                                "Legacy peer {Id} hit invalid-packet threshold; closing", Id);
                            return;
                        }

                        continue;
                }

                errors.MarkValidPacket();

                var ts = _context.Clock.UnixNanosNow();

                // Clipboard text is streamed as a sequence of ClipboardText
                // chunks + a ClipboardDataEnd terminator. Run them through the
                // reassembler instead of the single-packet converter.
                if (frame.Packet.Type is LegacyPackageType.ClipboardText or LegacyPackageType.ClipboardDataEnd)
                {
                    var clip = _clipboardReassembler.TryConsume(frame.Packet, ts);
                    if (clip is not null)
                    {
                        await _incoming.Writer.WriteAsync(clip, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                var evt = LegacyEventConverter.ToInputEvent(frame.Packet, ts);
                if (evt is null)
                {
                    _logger.LogTrace(
                        "Legacy peer {Id} dropped unsupported packet type {Type}", Id, frame.Packet.Type);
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
            _logger.LogWarning(ex, "Legacy read pump for peer {Id} failed", Id);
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
            await foreach (var evt in _outgoing.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (evt is ClipboardTextEvent clip)
                    {
                        var packets = LegacyClipboardFraming.Encode(
                            clip.Text,
                            _context.SelfId,
                            clip.Target,
                            () => Interlocked.Increment(ref _outgoingSeq));
                        foreach (var p in packets)
                        {
                            await _writer.WriteAsync(p, ct).ConfigureAwait(false);
                        }

                        await _writer.FlushAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    var id = Interlocked.Increment(ref _outgoingSeq);
                    var packet = LegacyEventConverter.FromInputEvent(evt, _context.SelfMachineName, id);
                    if (packet is null)
                    {
                        continue;
                    }

                    await _writer.WriteAsync(packet.Value, ct).ConfigureAwait(false);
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
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Legacy write pump for peer {Id} failed", Id);
            State = PeerState.Lost;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        _outgoing.Writer.TryComplete();

        if (_readPump is not null)
        {
            try
            {
                await _readPump.ConfigureAwait(false);
            }
            catch
            {
                // already logged
            }
        }

        if (_writePump is not null)
        {
            try
            {
                await _writePump.ConfigureAwait(false);
            }
            catch
            {
                // already logged
            }
        }

        if (_keepAlivePump is not null)
        {
            try
            {
                await _keepAlivePump.ConfigureAwait(false);
            }
            catch
            {
                // already logged
            }
        }

        _writeGate.Dispose();
        await _encryptStream.DisposeAsync().ConfigureAwait(false);
        await _decryptStream.DisposeAsync().ConfigureAwait(false);
        _cipher.Dispose();
        _tcp.Dispose();
        _cts.Dispose();
    }
}
