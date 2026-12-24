using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>Tunables of <see cref="NdjsonRpcServer"/>; the defaults are the production values.</summary>
public sealed class NdjsonRpcServerOptions
{
    /// <summary>
    /// Decides, right after a client connects, whether it may use the pipe.
    /// Returns the client's session id for the log. Default:
    /// <see cref="PipeAccess.IsClientInServerSession"/>.
    /// </summary>
    public PipeClientAuthorizer AuthorizeClient { get; init; } = PipeAccess.IsClientInServerSession;

    /// <summary>Longest request line accepted; a longer one closes the connection.</summary>
    public int MaxLineChars { get; init; } = BoundedLineReader.DefaultMaxLineChars;

    /// <summary>How long one client may hold up a push notification before it is dropped.</summary>
    public TimeSpan NotifyTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Accept-loop retry delays after a failure to create or connect a pipe instance.</summary>
    public TimeSpan AcceptRetryInitial { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <inheritdoc cref="AcceptRetryInitial"/>
    public TimeSpan AcceptRetryMax { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>See <see cref="NdjsonRpcServerOptions.AuthorizeClient"/>.</summary>
public delegate bool PipeClientAuthorizer(NamedPipeServerStream pipe, out uint clientSessionId);

/// <summary>
/// Simple newline-delimited JSON-RPC 2.0 server that listens on a
/// Windows named pipe. Each line on the pipe is one complete envelope
/// (request, response, or notification). Not designed for throughput —
/// only the WPF tray app talks to it, and only issues control commands.
/// </summary>
/// <remarks>
/// <para>Methods are registered via <see cref="RegisterMethod{TResult}(string, Func{JsonElement?, CancellationToken, Task{TResult}})"/>;
/// each handler receives the raw <see cref="JsonElement"/> params and returns
/// a strongly-typed result that the server serializes back. Multiple
/// concurrent clients are supported — the App's tray loop, main window,
/// and each settings page view can all hold their own connection without
/// fighting over a single pipe slot.</para>
/// <para>Failure behaviour: a client from another Windows session is
/// disconnected before it can send anything; a request line over
/// <see cref="NdjsonRpcServerOptions.MaxLineChars"/> gets an error response
/// and the connection is closed; a client that does not read its push
/// notifications within <see cref="NdjsonRpcServerOptions.NotifyTimeout"/>
/// is disconnected so it cannot delay the others; a failing accept is
/// retried with exponential backoff and jitter instead of spinning.</para>
/// </remarks>
public sealed class NdjsonRpcServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly ILogger _logger;
    private readonly NdjsonRpcServerOptions _options;
    private readonly Dictionary<string, Func<JsonElement?, RpcCallContext, CancellationToken, Task<object?>>> _methods = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<ClientSession, byte> _clients = new();
    private Task? _acceptLoop;

    public NdjsonRpcServer(string pipeName, ILogger? logger = null, NdjsonRpcServerOptions? options = null)
    {
        _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        _logger = logger ?? NullLogger.Instance;
        _options = options ?? new NdjsonRpcServerOptions();
    }

    /// <summary>
    /// Register a typed handler for <paramref name="method"/>. The
    /// handler receives the JSON params as a
    /// <see cref="JsonElement"/> (or <see langword="null"/> if the
    /// caller omitted params) and returns the result object to be JSON-
    /// serialized.
    /// </summary>
    public void RegisterMethod<TResult>(
        string method,
        Func<JsonElement?, CancellationToken, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        RegisterMethod<TResult>(method, (p, _, ct) => handler(p, ct));
    }

    /// <summary>
    /// Register a handler that also needs to act as the calling client (see
    /// <see cref="RpcCallContext"/>).
    /// </summary>
    public void RegisterMethod<TResult>(
        string method,
        Func<JsonElement?, RpcCallContext, CancellationToken, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(handler);

        _methods[method] = async (p, context, ct) => await handler(p, context, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Start accepting clients. The pipe exists when this returns (unless
    /// creating it failed, which is logged and retried): the accept loop runs
    /// here up to its first wait. Left to the thread pool, creating it could
    /// starve on a machine with few CPUs, because a client that waits for a
    /// missing pipe keeps a pool thread busy the whole time.
    /// </summary>
    public void Start()
    {
        _acceptLoop = RunAcceptLoopAsync(_cts.Token);
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        var backoff = new ExponentialBackoff(_options.AcceptRetryInitial, _options.AcceptRetryMax);
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            TimeSpan? retryDelay = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    PipeAccess.CreateServerSecurity());
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                backoff.Reset();

                if (!_options.AuthorizeClient(pipe, out var clientSession))
                {
                    _logger.LogWarning(
                        KvmLogEvents.IpcClientRejected,
                        "IPC client from session {ClientSession} refused: only clients in this process's session (or the agent's launcher) may connect",
                        clientSession);
                    continue;   // finally disposes the pipe, which disconnects it
                }

                // Fire-and-forget: serve this client on its own task so the
                // accept loop can immediately spin up a fresh pipe instance
                // for the next connecting client. Without this, any client
                // holding a long-lived connection (push subscriber) would
                // starve everyone else.
                // Not started with ct: a dispose before the task ran would
                // cancel it unrun, leaving the accepted pipe open and its
                // client's calls hanging until they time out. Once running,
                // ServeClientAsync sees ct and closes the pipe itself.
                var clientPipe = pipe;
                pipe = null;
                _ = Task.Run(() => ServeClientAsync(clientPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                retryDelay = backoff.NextDelay();
                _logger.LogWarning(
                    KvmLogEvents.IpcAcceptFailed,
                    ex,
                    "IPC server loop: connection failed ({Failures} in a row); retrying in {RetryDelayMs} ms",
                    backoff.Failures,
                    (long)retryDelay.Value.TotalMilliseconds);
            }
            finally
            {
                pipe?.Dispose();
            }

            if (retryDelay is { } delay)
            {
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task ServeClientAsync(NamedPipeServerStream pipe, CancellationToken serverCt)
    {
        using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        var ct = clientCts.Token;
        using (pipe)
        using (var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true))
        using (var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        })
        {
            var lines = new BoundedLineReader(reader, _options.MaxLineChars);
            var session = new ClientSession(writer, clientCts);
            var context = RpcCallContext.ForPipe(pipe);
            _clients.TryAdd(session, 0);

            // Logged only once the client is registered, so it already gets
            // push notifications and counts in every later RemainingClients.
            // Trace: every short-lived call from the App connects (#16).
            _logger.LogTrace(KvmLogEvents.IpcClientConnected, "IPC client connected");
            var disconnectReason = "Closed";
            Exception? disconnectFailure = null;
            try
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    string? line;
                    try
                    {
                        line = await lines.ReadLineAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        disconnectReason = session.DroppedBecause ?? "Cancelled";
                        return;
                    }
                    catch (LineTooLongException ex)
                    {
                        disconnectReason = "RequestTooLarge";
                        _logger.LogWarning(
                            KvmLogEvents.IpcRequestTooLarge,
                            "IPC request line exceeded {MaxChars} characters; closing the connection",
                            ex.MaxLineChars);
                        await TryWriteAsync(session, new RpcResponse("2.0", null, null,
                            new RpcError(RpcErrorCode.InvalidRequest, "Request too large", null)), ct)
                            .ConfigureAwait(false);
                        return;
                    }
                    catch (IOException ex)
                    {
                        disconnectReason = "Failed";
                        disconnectFailure = ex;
                        return;
                    }

                    if (line is null)
                    {
                        return;
                    }

                    RpcRequest? req;
                    try
                    {
                        req = JsonSerializer.Deserialize<RpcRequest>(line, RpcJson.Options);
                    }
                    catch (JsonException)
                    {
                        await WriteAsync(session, new RpcResponse("2.0", null, null,
                            new RpcError(RpcErrorCode.ParseError, "Invalid JSON", null)), ct)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (req is null)
                    {
                        continue;
                    }

                    if (req.Method is null || !_methods.TryGetValue(req.Method, out var handler))
                    {
                        await WriteAsync(session, new RpcResponse("2.0", req.Id, null,
                            new RpcError(RpcErrorCode.MethodNotFound,
                                $"Method not found: {req.Method}", null)), ct)
                            .ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        var resultObject = await handler(req.Params, context, ct).ConfigureAwait(false);
                        var resultJson = resultObject is null
                            ? (JsonElement?)null
                            : JsonSerializer.SerializeToElement(resultObject, RpcJson.Options);
                        await WriteAsync(session, new RpcResponse("2.0", req.Id, resultJson, null), ct)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        disconnectReason = session.DroppedBecause ?? "Cancelled";
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "IPC method {Method} threw", req.Method);
                        await WriteAsync(session, new RpcResponse("2.0", req.Id, null,
                            new RpcError(RpcErrorCode.InternalError, ex.Message, null)), ct)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException
                || (ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // A response write to a client that went away or was dropped.
                disconnectReason = session.DroppedBecause ?? "Failed";
                disconnectFailure = ex is OperationCanceledException ? null : ex;
            }
            finally
            {
                _clients.TryRemove(session, out _);

                // A client that closed its end is routine; anything else
                // may explain a tray that lost the service.
                _logger.Log(
                    disconnectReason == "Closed" ? LogLevel.Trace : LogLevel.Debug,
                    KvmLogEvents.IpcClientDisconnected,
                    disconnectFailure,
                    "IPC client disconnected ({Reason}), {RemainingClients} client(s) left",
                    disconnectReason,
                    _clients.Count);
            }
        }
    }

    /// <summary>True while at least one client is connected.</summary>
    public bool HasClients => !_clients.IsEmpty;

    /// <summary>
    /// Push a JSON-RPC 2.0 notification to every currently connected
    /// client, all of them in parallel. A client whose write fails or does
    /// not finish within <see cref="NdjsonRpcServerOptions.NotifyTimeout"/>
    /// is disconnected (it reconnects on its own); the others still get the
    /// notification. Never throws for a client failure.
    /// </summary>
    public async Task NotifyAsync(string method, object? parameters, CancellationToken ct = default)
    {
        if (_clients.IsEmpty)
        {
            return;
        }

        var paramsElement = parameters is null
            ? (JsonElement?)null
            : JsonSerializer.SerializeToElement(parameters, RpcJson.Options);
        var note = new RpcRequest("2.0", null, method, paramsElement);
        var json = JsonSerializer.Serialize(note, RpcJson.Options);

        await Task.WhenAll(_clients.Keys.Select(session => NotifyOneAsync(session, method, json, ct)))
            .ConfigureAwait(false);
    }

    private async Task NotifyOneAsync(ClientSession session, string method, string json, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Token);
        timeout.CancelAfter(_options.NotifyTimeout);
        var locked = false;
        try
        {
            await session.Lock.WaitAsync(timeout.Token).ConfigureAwait(false);
            locked = true;
            await session.Writer.WriteLineAsync(json.AsMemory(), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !session.Token.IsCancellationRequested)
        {
            _logger.LogInformation(
                KvmLogEvents.IpcNotifyTimedOut,
                "IPC client did not take push {Method} within {TimeoutMs} ms; disconnecting it",
                method,
                (long)_options.NotifyTimeout.TotalMilliseconds);
            Drop(session, "NotifyTimeout");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Drop(session, "Failed");
        }
        finally
        {
            if (locked)
            {
                try
                {
                    session.Lock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void Drop(ClientSession session, string reason)
    {
        _clients.TryRemove(session, out _);
        session.Drop(reason);
    }

    private static async ValueTask WriteAsync(ClientSession session, RpcResponse resp, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(resp, RpcJson.Options);
        await session.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await session.Writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            session.Lock.Release();
        }
    }

    private static async ValueTask TryWriteAsync(ClientSession session, RpcResponse resp, CancellationToken ct)
    {
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(1));
            await WriteAsync(session, resp, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best effort: the connection is being closed anyway.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch
            {
                // already logged
            }
        }

        _cts.Dispose();
    }

    private sealed class ClientSession(StreamWriter writer, CancellationTokenSource lifetime)
    {
        private string? _droppedBecause;

        public StreamWriter Writer { get; } = writer;

        public SemaphoreSlim Lock { get; } = new(1, 1);

        public CancellationToken Token { get; } = lifetime.Token;

        public string? DroppedBecause => Volatile.Read(ref _droppedBecause);

        /// <summary>Ends the client's serve loop; its pipe is closed there.</summary>
        public void Drop(string reason)
        {
            Interlocked.CompareExchange(ref _droppedBecause, reason, null);
            try
            {
                lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The serve loop already ended.
            }
        }
    }
}
