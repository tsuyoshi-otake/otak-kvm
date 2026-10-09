using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// Simple newline-delimited JSON-RPC 2.0 server that listens on a
/// Windows named pipe. Each line on the pipe is one complete envelope
/// (request, response, or notification). Not designed for throughput —
/// only the WPF tray app talks to it, and only issues control commands.
/// </summary>
/// <remarks>
/// Methods are registered via <see cref="RegisterMethod{TResult}"/>; each
/// handler receives the raw <see cref="JsonElement"/> params and returns
/// a strongly-typed result that the server serializes back. Multiple
/// concurrent clients are supported — the App's tray loop, main window,
/// and each settings page view can all hold their own connection without
/// fighting over a single pipe slot.
/// </remarks>
public sealed class NdjsonRpcServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _pipeName;
    private readonly ILogger _logger;
    private readonly Dictionary<string, Func<JsonElement?, CancellationToken, Task<object?>>> _methods = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<ClientSession, byte> _clients = new();
    private Task? _acceptLoop;

    public NdjsonRpcServer(string pipeName, ILogger? logger = null)
    {
        _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        _logger = logger ?? NullLogger.Instance;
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
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(handler);

        _methods[method] = async (p, ct) => await handler(p, ct).ConfigureAwait(false);
    }

    public void Start()
    {
        _acceptLoop = Task.Run(() => RunAcceptLoopAsync(_cts.Token));
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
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

                // Fire-and-forget: serve this client on its own task so the
                // accept loop can immediately spin up a fresh pipe instance
                // for the next connecting client. Without this, any client
                // holding a long-lived connection (push subscriber) would
                // starve everyone else.
                var clientPipe = pipe;
                pipe = null;
                _ = Task.Run(() => ServeClientAsync(clientPipe, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "IPC server loop: connection failed");
            }
            finally
            {
                pipe?.Dispose();
            }
        }
    }

    private async Task ServeClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        using (var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true))
        using (var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        })
        {
            var session = new ClientSession(writer);
            _clients.TryAdd(session, 0);

            // Logged only once the client is registered, so it already gets
            // push notifications and counts in every later RemainingClients.
            _logger.LogDebug(KvmLogEvents.IpcClientConnected, "IPC client connected");
            var disconnectReason = "Closed";
            Exception? disconnectFailure = null;
            try
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        disconnectReason = "Cancelled";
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
                        req = JsonSerializer.Deserialize<RpcRequest>(line, Options);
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

                    if (!_methods.TryGetValue(req.Method, out var handler))
                    {
                        await WriteAsync(session, new RpcResponse("2.0", req.Id, null,
                            new RpcError(RpcErrorCode.MethodNotFound,
                                $"Method not found: {req.Method}", null)), ct)
                            .ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        var resultObject = await handler(req.Params, ct).ConfigureAwait(false);
                        var resultJson = resultObject is null
                            ? (JsonElement?)null
                            : JsonSerializer.SerializeToElement(resultObject, Options);
                        await WriteAsync(session, new RpcResponse("2.0", req.Id, resultJson, null), ct)
                            .ConfigureAwait(false);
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
            finally
            {
                _clients.TryRemove(session, out _);
                _logger.LogDebug(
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
    /// client. Silently no-ops when nobody is connected or an individual
    /// write fails (the client will reconnect on its own).
    /// </summary>
    public async Task NotifyAsync(string method, object? parameters, CancellationToken ct = default)
    {
        if (_clients.IsEmpty)
        {
            return;
        }

        var paramsElement = parameters is null
            ? (JsonElement?)null
            : JsonSerializer.SerializeToElement(parameters, Options);
        var note = new RpcRequest("2.0", null, method, paramsElement);
        var json = JsonSerializer.Serialize(note, Options);

        foreach (var session in _clients.Keys)
        {
            await session.Lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await session.Writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                _clients.TryRemove(session, out _);
            }
            catch (ObjectDisposedException)
            {
                _clients.TryRemove(session, out _);
            }
            finally
            {
                session.Lock.Release();
            }
        }
    }

    private static async ValueTask WriteAsync(ClientSession session, RpcResponse resp, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(resp, Options);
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

    private sealed class ClientSession
    {
        public StreamWriter Writer { get; }
        public SemaphoreSlim Lock { get; } = new(1, 1);

        public ClientSession(StreamWriter writer) => Writer = writer;
    }
}
