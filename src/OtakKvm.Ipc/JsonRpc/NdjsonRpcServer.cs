using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
/// a strongly-typed result that the server serializes back. The server
/// accepts a single connection at a time (sufficient because only the
/// tray app connects).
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
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private StreamWriter? _activeWriter;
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
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                _logger.LogInformation("IPC client connected");
                await ServeClientAsync(pipe, ct).ConfigureAwait(false);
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
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };

        Volatile.Write(ref _activeWriter, writer);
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
                return;
            }
            catch (IOException)
            {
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
                await WriteAsync(writer, new RpcResponse("2.0", null, null,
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
                await WriteAsync(writer, new RpcResponse("2.0", req.Id, null,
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
                await WriteAsync(writer, new RpcResponse("2.0", req.Id, resultJson, null), ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "IPC method {Method} threw", req.Method);
                await WriteAsync(writer, new RpcResponse("2.0", req.Id, null,
                    new RpcError(RpcErrorCode.InternalError, ex.Message, null)), ct)
                    .ConfigureAwait(false);
            }
        }
        }
        finally
        {
            Volatile.Write(ref _activeWriter, null);
        }
    }

    /// <summary>
    /// Push a JSON-RPC 2.0 notification to the currently connected client,
    /// if any. Silently no-ops when nobody is connected or the write fails
    /// (the client will reconnect on its own).
    /// </summary>
    public async Task NotifyAsync(string method, object? parameters, CancellationToken ct = default)
    {
        var writer = Volatile.Read(ref _activeWriter);
        if (writer is null)
        {
            return;
        }

        var paramsElement = parameters is null
            ? (JsonElement?)null
            : JsonSerializer.SerializeToElement(parameters, Options);
        var note = new RpcRequest("2.0", null, method, paramsElement);
        var json = JsonSerializer.Serialize(note, Options);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            Volatile.Write(ref _activeWriter, null);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async ValueTask WriteAsync(StreamWriter writer, RpcResponse resp, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(resp, Options);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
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
        _writeLock.Dispose();
    }
}
