using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// Counterpart to <see cref="NdjsonRpcServer"/>: opens a client pipe,
/// sends requests, reads matching responses, and dispatches server-
/// initiated notifications to <see cref="NotificationReceived"/>.
/// </summary>
/// <remarks>
/// A background read loop demultiplexes inbound lines: responses
/// (has <c>id</c>) resolve pending call handles; notifications
/// (<c>id</c> omitted) raise <see cref="NotificationReceived"/>.
/// </remarks>
public sealed class NdjsonRpcClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _pipeName;
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RpcResponse>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private readonly Task _readLoop;
    private int _nextId;

    public event EventHandler<RpcNotificationEventArgs>? NotificationReceived;

    private NdjsonRpcClient(string pipeName, NamedPipeClientStream pipe)
    {
        _pipeName = pipeName;
        _pipe = pipe;
        _reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
        _readLoop = Task.Run(() => RunReadLoopAsync(_readCts.Token));
    }

    public string PipeName => _pipeName;

    public static async Task<NdjsonRpcClient> ConnectAsync(
        string pipeName,
        TimeSpan? connectTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pipeName);
        var pipe = new NamedPipeClientStream(
            serverName: ".",
            pipeName: pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (connectTimeout is { } to)
        {
            timeoutCts.CancelAfter(to);
        }

        try
        {
            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            PipeAccess.VerifyServerOwner(pipe);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        return new NdjsonRpcClient(pipeName, pipe);
    }

    public async Task<TResult> CallAsync<TResult>(
        string method,
        object? parameters = null,
        CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var paramsElement = parameters is null
            ? (JsonElement?)null
            : JsonSerializer.SerializeToElement(parameters, Options);
        var req = new RpcRequest("2.0", id, method, paramsElement);
        var reqJson = JsonSerializer.Serialize(req, Options);

        var tcs = new TaskCompletionSource<RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        RpcResponse resp;
        try
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _writer.WriteLineAsync(reqJson.AsMemory(), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            resp = await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            // A cancelled or timed-out call never gets its response routed
            // here; drop the entry so it does not accumulate.
            _pending.TryRemove(id, out _);
        }

        if (resp.Error is { } err)
        {
            throw new RpcException(err.Code, err.Message);
        }

        if (resp.Result is not { } result)
        {
            if (default(TResult) is null)
            {
                return default!;
            }

            throw new InvalidDataException("IPC response had no result.");
        }

        return result.Deserialize<TResult>(Options)
            ?? throw new InvalidDataException("IPC response deserialized to null.");
    }

    private async Task RunReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException)
                {
                    break;
                }

                if (line is null)
                {
                    break;
                }

                // Notifications have no "id"; peek to decide.
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null;

                if (hasId)
                {
                    var resp = JsonSerializer.Deserialize<RpcResponse>(line, Options);
                    if (resp?.Id is { } id && _pending.TryRemove(id, out var tcs))
                    {
                        tcs.TrySetResult(resp);
                    }
                }
                else
                {
                    var req = JsonSerializer.Deserialize<RpcRequest>(line, Options);
                    if (req is not null)
                    {
                        try
                        {
                            NotificationReceived?.Invoke(this, new RpcNotificationEventArgs(req.Method, req.Params));
                        }
                        catch { /* subscriber errors must not break the read loop */ }
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, tcs) in _pending)
            {
                tcs.TrySetException(new IOException("IPC pipe closed."));
            }
            _pending.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _readCts.Cancel();
        try { await _readLoop.ConfigureAwait(false); } catch { }
        _reader.Dispose();
        _writer.Dispose();
        _pipe.Dispose();
        _writeLock.Dispose();
        _readCts.Dispose();
    }
}

public sealed class RpcNotificationEventArgs : EventArgs
{
    public RpcNotificationEventArgs(string method, JsonElement? parameters)
    {
        Method = method;
        Params = parameters;
    }

    public string Method { get; }
    public JsonElement? Params { get; }
}

public sealed class RpcException : Exception
{
    public RpcException(int code, string message) : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}
