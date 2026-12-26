using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Server;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Result of one clipboard transfer. Not a framework-wide type — only the
/// 15100 subconnection uses this.
/// </summary>
public sealed record LegacyClipboardTransfer(
    LegacyClipboardHeader Header,
    byte[] Payload,
    MachineId PeerId,
    string PeerName);

/// <summary>What a pull brought.</summary>
/// <param name="Header">What the peer offered.</param>
/// <param name="Payload">Null when that was not an image, or too large, and was not read.</param>
public sealed record LegacyImagePull(LegacyClipboardHeader Header, byte[]? Payload);

/// <summary>
/// Client side of the MWB port-15100 clipboard subconnection: dial, prime,
/// shake hand, and then either write a header and payload
/// (<see cref="SendAsync"/>) or read them (<see cref="PullImageAsync"/>).
/// </summary>
/// <remarks>
/// Cancelling closes the connection, whatever step it is at, and ends the
/// call with <see cref="OperationCanceledException"/>.
/// </remarks>
public sealed class LegacyClipboardChannelClient
{
    /// <summary>
    /// Most an image pull reads: MWB sends the buffer it encoded the PNG
    /// into, which can be twice the size of the PNG.
    /// </summary>
    private const int MaxPulledBytes = 2 * ClipboardPng.MaxBytes;

    /// <summary>
    /// Longest wait for the peer to do its part of a push: answer the
    /// handshake, take the next <see cref="WriteChunkBytes"/>, or close once it
    /// has everything. An MWB that is busy with another transfer does none of
    /// these and leaves the connection open.
    /// </summary>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(30);

    private const int WriteChunkBytes = 64 * 1024;

    /// <summary>
    /// A peer that refuses closes before our last bytes reach it, and they
    /// answer with a reset. Its close can arrive first, so this is how long a
    /// reset may follow: a round trip.
    /// </summary>
    private static readonly TimeSpan ResetGrace = TimeSpan.FromMilliseconds(200);

    private readonly LegacyPeerLite _context;
    private readonly ILogger _logger;
    private readonly TimeSpan _stallTimeout;

    public LegacyClipboardChannelClient(LegacyPeerLite context, ILogger? logger = null, TimeSpan? stallTimeout = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _logger = logger ?? NullLogger.Instance;
        _stallTimeout = stallTimeout ?? DefaultStallTimeout;
    }

    /// <summary>
    /// Dial <paramref name="endpoint"/> and push one payload. Returns once the
    /// peer has read all of it and closed the connection.
    /// </summary>
    /// <remarks>
    /// MWB has no answer that says "received": it closes in good order when it
    /// has read everything, and a refusal shows only as a connection cut with
    /// bytes still unread. A failure on its side after that (a full disk) stays
    /// unknown; an otak-kvm peer resets the connection then.
    /// </remarks>
    /// <exception cref="SocketException">No connection to the peer.</exception>
    /// <exception cref="LegacyTransferNotReceivedException">The peer has another
    /// security code or scheme, refused, or stopped taking part.</exception>
    public async Task SendAsync(
        IPEndPoint endpoint,
        LegacyClipboardHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(header);
        if (payload.Length != header.DataSize)
        {
            throw new ArgumentException(
                $"Payload length ({payload.Length}) must match header.DataSize ({header.DataSize}).",
                nameof(payload));
        }

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connected = false;
        try
        {
            await ConnectAsync(endpoint, SendOverAsync, stall.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (connected && !ct.IsCancellationRequested)
        {
            throw new LegacyTransferNotReceivedException(ex);
        }

        async Task<bool> SendOverAsync(TcpClient tcp)
        {
            connected = true;
            stall.CancelAfter(_stallTimeout);

            // Disposal flushes the final zero-padded CBC block, so the payload
            // is only complete on the wire once this scope ends without error.
            await using (var streams = await OpenAsync(tcp, stall.Token).ConfigureAwait(false))
            {
                await ShakeHandsAsync(streams, PushHandshake(header), stall.Token).ConfigureAwait(false);
                await streams.ReadEndAsync(stall.Token).ConfigureAwait(false);

                var enc = streams.EncryptStream;
                await enc.WriteAsync(header.ToBytes(), stall.Token).ConfigureAwait(false);
                for (var sent = 0; sent < payload.Length; sent += WriteChunkBytes)
                {
                    stall.CancelAfter(_stallTimeout);
                    var chunk = payload.Slice(sent, Math.Min(WriteChunkBytes, payload.Length - sent));
                    await enc.WriteAsync(chunk, stall.Token).ConfigureAwait(false);
                }

                await enc.FlushAsync(stall.Token).ConfigureAwait(false);
                await streams.CompleteWritingAsync(stall.Token).ConfigureAwait(false);
            }

            stall.CancelAfter(_stallTimeout);
            await WaitUntilTakenAsync(tcp.Client, stall.Token).ConfigureAwait(false);
            return true;
        }
    }

    private LegacyDATA PushHandshake(LegacyClipboardHeader header)
    {
        var packet = LegacyClipboardHandshake.Build(_context.SelfId, _context.SelfName, push: true);
        if (header.Kind == LegacyClipboardKind.File)
        {
            packet.PostAction = LegacyClipboardHandshake.SaveToDesktopFolder;
        }

        return packet;
    }

    // Throws when the peer cuts the connection instead of closing it. What it
    // still writes (its last cipher block) has no meaning here.
    private static async Task WaitUntilTakenAsync(Socket socket, CancellationToken ct)
    {
        socket.Shutdown(SocketShutdown.Send);
        var rest = new byte[256];
        while (await socket.ReceiveAsync(rest, SocketFlags.None, ct).ConfigureAwait(false) > 0)
        {
        }

        await Task.Delay(ResetGrace, ct).ConfigureAwait(false);
        await socket.ReceiveAsync(rest, SocketFlags.None, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Dial <paramref name="endpoint"/> and ask for what the peer has on its
    /// clipboard. Only an image is read; for anything else, and for an image
    /// that is too large, the connection is closed after the header.
    /// </summary>
    public Task<LegacyImagePull> PullImageAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return ConnectAsync(endpoint, PullOverAsync, ct);

        async Task<LegacyImagePull> PullOverAsync(TcpClient tcp)
        {
            var streams = await OpenAsync(tcp, ct).ConfigureAwait(false);
            try
            {
                await ShakeHandsAsync(streams, LegacyClipboardHandshake.Build(_context.SelfId, _context.SelfName), ct).ConfigureAwait(false);
                await streams.CompleteWritingAsync(ct).ConfigureAwait(false);
                var header = await LegacyClipboardChannelServer.ReadHeaderAsync(streams.DecryptStream, ct).ConfigureAwait(false);
                if (header.Kind != LegacyClipboardKind.Image || header.DataSize is < 0 or > MaxPulledBytes)
                {
                    return new LegacyImagePull(header, null);
                }

                var payload = new byte[header.DataSize];
                await streams.DecryptStream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
                await streams.ReadEndAsync(ct).ConfigureAwait(false);
                return new LegacyImagePull(header, payload);
            }
            finally
            {
                // The peer closes once it has sent everything, so our final
                // block often finds nobody there.
                await LegacyClipboardChannelServer.DisposeQuietlyAsync(streams).ConfigureAwait(false);
            }
        }
    }

    private static async Task<T> ConnectAsync<T>(IPEndPoint endpoint, Func<TcpClient, Task<T>> transfer, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        tcp.NoDelay = true;

        // Disposing the streams writes to the socket without a token.
        await using var abort = ct.Register(tcp.Close).ConfigureAwait(false);
        try
        {
            await tcp.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return await transfer(tcp).ConfigureAwait(false);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("The clipboard transfer was cancelled.", ex, ct);
        }
    }

    private Task<MwbSecureStreams> OpenAsync(TcpClient tcp, CancellationToken ct) =>
        MwbSecureStreams.OpenAsync(tcp.GetStream(), _context.SecurityCode, _context.Compat, LegacyClipboardHandshake.Channel, ct);

    private async Task ShakeHandsAsync(MwbSecureStreams streams, LegacyDATA outgoing, CancellationToken ct)
    {
        var peer = await LegacyClipboardHandshake.ExchangeAsync(streams.EncryptStream, streams.DecryptStream, outgoing, ct)
            .ConfigureAwait(false);
        _logger.LogDebug(
            "Clipboard channel handshook with {Peer} (src=0x{Src:X8})",
            peer.ReadMachineName(), peer.Src);
    }
}

/// <summary>
/// The peer answered but did not take the whole transfer.
/// </summary>
public sealed class LegacyTransferNotReceivedException(Exception reason)
    : IOException("The peer did not take the transfer.", reason);

/// <summary>
/// Limits on the receiving side of the 15100 subconnection.
/// </summary>
/// <param name="SetupTimeout">Scheme detection, the handshake and the header
/// must all arrive within this time.</param>
/// <param name="ReadIdleTimeout">While the payload streams, a read that brings
/// nothing for this long ends the transfer.</param>
/// <param name="TransferTimeout">The whole transfer, setup included, must end
/// within this time, so a peer trickling bytes cannot hold a slot forever.</param>
/// <param name="MaxConcurrentTransfers">Transfers received at once; further
/// connections wait in the listen backlog.</param>
public sealed record LegacyClipboardLimits(
    TimeSpan SetupTimeout,
    TimeSpan ReadIdleTimeout,
    TimeSpan TransferTimeout,
    int MaxConcurrentTransfers)
{
    /// <summary>
    /// 10 s setup, 30 s without data, 10 minutes in all (100 MB at about
    /// 1.4 Mbit/s), 4 at once.
    /// </summary>
    public static LegacyClipboardLimits Default { get; } = new(
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), MaxConcurrentTransfers: 4);
}

/// <summary>
/// Server side of the MWB port-15100 clipboard subconnection: accepts
/// connections, and for each one detects its encryption scheme, shakes
/// hands, reads the header and <c>header.DataSize</c> raw bytes, and hands
/// the complete transfer to the caller.
/// </summary>
/// <remarks>
/// <para>Like <see cref="Server.LegacyTcpServer"/>, one listener serves
/// senders of every <see cref="MwbCompat"/>; <see cref="LegacyPeerLite.Compat"/>
/// only sets which scheme is tried first.</para>
/// <para>Every connection ends in exactly one way: rejected (subnet policy,
/// timeout, oversized or malformed header, wrong code, closed early; logged
/// as <see cref="KvmLogEvents.ClipboardTransferRejected"/>), or received
/// (<see cref="KvmLogEvents.ClipboardTransferReceived"/>) and handed to the
/// caller, whose failure is logged here too. None of them stops the
/// listener.</para>
/// <para>An <see cref="InboundThrottle"/> admits each connection before
/// scheme detection, until its handshake succeeds, and keeps rejection
/// lines to one per source and minute (#33).</para>
/// </remarks>
public sealed class LegacyClipboardChannelServer : IAsyncDisposable
{
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly LegacyPeerLite _context;
    private readonly TcpListener _listener;
    private readonly ILogger _logger;
    private readonly Func<IPAddress, bool>? _inboundIpValidator;
    private readonly LegacyClipboardLimits _limits;
    private readonly InboundThrottle _throttle;
    private volatile bool _stopped;

    /// <param name="throttle">Admission and rejection-log limits; one with
    /// <see cref="InboundThrottleLimits.Default"/> when null.</param>
    public LegacyClipboardChannelServer(
        LegacyPeerLite context,
        IPEndPoint endpoint,
        ILogger? logger = null,
        Func<IPAddress, bool>? inboundIpValidator = null,
        LegacyClipboardLimits? limits = null,
        InboundThrottle? throttle = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _limits = limits ?? LegacyClipboardLimits.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxConcurrentTransfers, 1, nameof(limits));
        _listener = LegacyListener.Create(endpoint);
        _logger = logger ?? NullLogger.Instance;
        _inboundIpValidator = inboundIpValidator;
        _throttle = throttle ?? new InboundThrottle();
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public void Start() => _listener.Start();

    /// <summary>
    /// Receive transfers until <paramref name="ct"/> is cancelled or the
    /// server is disposed, handing each complete one to
    /// <paramref name="onTransfer"/>. The handler runs inside the transfer's
    /// slot, so at most <see cref="LegacyClipboardLimits.MaxConcurrentTransfers"/>
    /// payloads are held at once. When it returns false or throws, the
    /// connection is reset, which tells the sender that its content was not
    /// kept (<see cref="LegacyClipboardChannelClient.SendAsync"/>). Returns
    /// once every transfer in progress has ended.
    /// </summary>
    public async Task RunAsync(
        Func<LegacyClipboardTransfer, CancellationToken, Task<bool>> onTransfer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onTransfer);
        var slots = new SemaphoreSlim(_limits.MaxConcurrentTransfers, _limits.MaxConcurrentTransfers);
        try
        {
            while (!ct.IsCancellationRequested && !_stopped)
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    slots.Release();
                    if (_stopped || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    _logger.LogWarning(ex, "Legacy clipboard accept failed");
                    await Task.Delay(AcceptRetryDelay, ct).ConfigureAwait(false);
                    continue;
                }
                catch
                {
                    slots.Release();
                    throw;
                }

                _ = ServeAsync(tcp, onTransfer, slots, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            // Every running transfer holds a slot until it ends; taking them
            // all back means none is left running when this returns.
            for (var i = 0; i < _limits.MaxConcurrentTransfers; i++)
            {
                await slots.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            slots.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        _stopped = true;
        _listener.Stop();
        return ValueTask.CompletedTask;
    }

    private async Task ServeAsync(
        TcpClient tcp,
        Func<LegacyClipboardTransfer, CancellationToken, Task<bool>> onTransfer,
        SemaphoreSlim slots,
        CancellationToken ct)
    {
        var startedAt = Stopwatch.GetTimestamp();
        string? endpoint = null;
        try
        {
            using (tcp)
            {
                var remote = tcp.Client.RemoteEndPoint as IPEndPoint;
                endpoint = EndpointText.Format(remote);
                var address = remote is null ? null : LegacyListener.ClientAddress(remote);
                if (_inboundIpValidator is not null
                    && address is not null
                    && !_inboundIpValidator(address))
                {
                    LogRejected(address, endpoint, "SubnetPolicy", startedAt);
                    return;
                }

                InboundAdmission? admission = null;
                if (address is not null && !_throttle.TryAdmit(address, out admission, out var refusal))
                {
                    LogRejected(address, endpoint, refusal, startedAt);
                    return;
                }

                ReceiveOutcome outcome;
                using (admission)
                {
                    outcome = await ReceiveAsync(tcp, admission, startedAt, ct).ConfigureAwait(false);
                }

                if (outcome.Transfer is not { } transfer)
                {
                    LogRejected(address, endpoint, outcome.Reason!, startedAt, outcome.Error);
                    return;
                }

                _logger.LogInformation(
                    KvmLogEvents.ClipboardTransferReceived,
                    "Received a {Kind} transfer of {Bytes} bytes from {PeerId} {Name} ({Compat}) in {ElapsedMs} ms",
                    transfer.Header.Kind, transfer.Payload.Length, transfer.PeerId, transfer.PeerName, outcome.Compat, ElapsedMs(startedAt));
                var kept = false;
                try
                {
                    kept = await onTransfer(transfer, ct).ConfigureAwait(false);
                }
                finally
                {
                    // Also when the handler throws or the service stops.
                    if (!kept)
                    {
                        Reset(tcp.Client);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Handling a clipboard transfer from {Endpoint} failed", endpoint);
        }
        finally
        {
            slots.Release();
        }
    }

    // Closes the socket itself: closing the TcpClient shuts the connection
    // down in good order first, and the sender takes that for success.
    private static void Reset(Socket socket)
    {
        socket.LingerState = new LingerOption(enable: true, seconds: 0);
        socket.Dispose();
    }

    private readonly record struct ReceiveOutcome(
        LegacyClipboardTransfer? Transfer, MwbCompat Compat, string? Reason, Exception? Error);

    // Ends the admission with Succeed once the peer's handshake arrived;
    // the caller disposes it, which counts every earlier end as a failure.
    private async Task<ReceiveOutcome> ReceiveAsync(
        TcpClient tcp, InboundAdmission? admission, long startedAt, CancellationToken ct)
    {
        tcp.NoDelay = true;
        var transferEnds = startedAt + (long)(_limits.TransferTimeout.TotalSeconds * Stopwatch.Frequency);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Shorter(_limits.SetupTimeout, _limits.TransferTimeout));
        var phase = ReceivePhase.Detect;
        var transferDeadlineArmed = false;
        MwbSecureStreams? streams = null;
        try
        {
            streams = await MwbSecureStreams.AcceptAsync(
                tcp.GetStream(),
                _context.SecurityCode,
                _context.Compat,
                LegacyClipboardHandshake.Channel,
                _limits.SetupTimeout,
                deadline.Token).ConfigureAwait(false);
            var dec = streams.DecryptStream;

            phase = ReceivePhase.Setup;
            var outgoing = LegacyClipboardHandshake.Build(_context.SelfId, _context.SelfName);
            var peer = await LegacyClipboardHandshake.ExchangeAsync(streams.EncryptStream, dec, outgoing, deadline.Token)
                .ConfigureAwait(false);
            admission?.Succeed();

            // Under this scheme only the side with the payload writes from here
            // on, and a peer that does not push wants ours. Older schemes leave
            // it open: otak-kvm up to 0.1.14 sends files without announcing a
            // push.
            if (streams.Compat == MwbCompat.PowerToysAuthenticated && peer.Type != LegacyPackageType.ClipboardPush)
            {
                await DisposeQuietlyAsync(streams).ConfigureAwait(false);
                return new ReceiveOutcome(null, streams.Compat, "Unsupported", null);
            }

            await streams.CompleteWritingAsync(deadline.Token).ConfigureAwait(false);
            var header = await ReadHeaderAsync(dec, deadline.Token).ConfigureAwait(false);
            if (!header.HasAcceptableSize)
            {
                await DisposeQuietlyAsync(streams).ConfigureAwait(false);
                return new ReceiveOutcome(null, streams.Compat, "TooLarge", null);
            }

            phase = ReceivePhase.Payload;
            var payload = new byte[header.DataSize];
            var total = 0;
            while (total < payload.Length)
            {
                var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), transferEnds);

                // The reason follows the limit the timer is set for, not the
                // clock read after it fired: a timer can fire a millisecond
                // before the Stopwatch reaches transferEnds, which made a cut
                // at the transfer deadline look like an idle one.
                transferDeadlineArmed = left <= _limits.ReadIdleTimeout;
                if (left <= TimeSpan.Zero)
                {
                    throw new TimeoutException("The transfer took too long.");
                }

                deadline.CancelAfter(transferDeadlineArmed ? left : _limits.ReadIdleTimeout);
                var n = await dec.ReadAsync(payload.AsMemory(total), deadline.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new EndOfStreamException($"Peer closed with {total}/{payload.Length} bytes delivered.");
                }

                total += n;
            }

            await streams.ReadEndAsync(deadline.Token).ConfigureAwait(false);
            await streams.DisposeAsync().ConfigureAwait(false);
            return new ReceiveOutcome(
                new LegacyClipboardTransfer(header, payload, new MachineId(peer.Src), peer.ReadMachineName()),
                streams.Compat,
                null,
                null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (streams is not null)
            {
                await DisposeQuietlyAsync(streams).ConfigureAwait(false);
            }

            var reason = RejectReason(ex, phase, transferDeadlineArmed);
            return new ReceiveOutcome(null, streams?.Compat ?? _context.Compat, reason, reason == "Error" ? ex : null);
        }
        catch
        {
            if (streams is not null)
            {
                await DisposeQuietlyAsync(streams).ConfigureAwait(false);
            }

            throw;
        }
    }

    private enum ReceivePhase
    {
        Detect,
        Setup,
        Payload,
    }

    // A timeout here is the server's own deadline: the caller's token was
    // not cancelled (ReceiveAsync filters that case out).
    private static string RejectReason(Exception ex, ReceivePhase phase, bool transferDeadlineArmed) => ex switch
    {
        TimeoutException or OperationCanceledException when phase == ReceivePhase.Payload =>
            transferDeadlineArmed ? "TransferTimeout" : "IdleTimeout",
        TimeoutException or OperationCanceledException => "SetupTimeout",
        AuthenticationTagMismatchException when phase == ReceivePhase.Detect => "SecurityCodeMismatch",
        InvalidDataException when phase == ReceivePhase.Detect => "UnknownScheme",
        InvalidDataException or AuthenticationTagMismatchException => "Malformed",
        EndOfStreamException or IOException => "PeerClosed",
        _ => "Error",
    };

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    // One line per source and RejectLogInterval; NotLogged counts the
    // rejections of that source left out since its previous line.
    private void LogRejected(
        IPAddress? address, string? endpoint, string reason, long startedAt, Exception? exception = null)
    {
        var notLogged = 0;
        if (address is not null && !_throttle.ShouldLogRejection(address, out notLogged))
        {
            return;
        }

        _logger.Log(
            reason is "SubnetPolicy" or "TooLarge" or "Error" ? LogLevel.Warning : LogLevel.Information,
            KvmLogEvents.ClipboardTransferRejected,
            exception,
            "Rejected clipboard connection {Endpoint}: {Reason} after {ElapsedMs} ms ({NotLogged} not logged before)",
            endpoint, reason, ElapsedMs(startedAt), notLogged);
    }

    private static long ElapsedMs(long startedAt) =>
        (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

    internal static async Task<LegacyClipboardHeader> ReadHeaderAsync(Stream stream, CancellationToken ct)
    {
        var raw = new byte[LegacyClipboardHeader.WireSize];
        await stream.ReadExactlyAsync(raw, ct).ConfigureAwait(false);
        return LegacyClipboardHeader.TryParse(raw)
            ?? throw new InvalidDataException("Malformed clipboard header.");
    }

    // For when nothing of ours is left to deliver: the final-block flush on
    // a socket the peer closed adds nothing.
    internal static async Task DisposeQuietlyAsync(MwbSecureStreams streams)
    {
        try
        {
            await streams.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Security.Cryptography.CryptographicException)
        {
        }
    }
}

/// <summary>
/// Minimal per-peer context for the clipboard subconnection. Separate from
/// <c>LegacyPeerContext</c> because the 15100 channel does not use a
/// clock / keep-alive / packet id counter.
/// </summary>
public sealed record LegacyPeerLite(
    MachineId SelfId,
    string SelfName,
    string SecurityCode,
    MwbCompat Compat = MwbCompat.Garage);

/// <summary>Where a peer takes clipboard transfers, and how to speak to it.</summary>
public sealed record LegacyClipboardRoute(IPEndPoint EndPoint, LegacyPeerLite Context);
