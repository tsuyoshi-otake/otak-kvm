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
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly string _pipeName;
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly BoundedLineReader _lines;
    private readonly StreamWriter _writer;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RpcResponse>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private readonly Task _readLoop;
    private int _nextId;
    private int _malformedLines;

    public event EventHandler<RpcNotificationEventArgs>? NotificationReceived;

    private NdjsonRpcClient(string pipeName, NamedPipeClientStream pipe)
    {
        _pipeName = pipeName;
        _pipe = pipe;
        _reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        _lines = new BoundedLineReader(_reader);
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
            PipeOptions.Asynchronous,
            // The Service opens files the user names (uploadFile) as the
            // user, not as LocalSystem; that needs an impersonation token.
            System.Security.Principal.TokenImpersonationLevel.Impersonation);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (connectTimeout is { } to)
        {
            timeoutCts.CancelAfter(to);
        }

        try
        {
            await ConnectAsync(pipe, timeoutCts.Token).ConfigureAwait(false);
            PipeAccess.VerifyServerOwner(pipe);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        return new NdjsonRpcClient(pipeName, pipe);
    }

    /// <summary>
    /// Try until the pipe accepts, waiting between tries without a thread.
    /// <see cref="NamedPipeClientStream.ConnectAsync(CancellationToken)"/>
    /// holds a pool thread for the whole wait: on a machine with 2 CPUs, four
    /// clients waiting for a missing Service delayed every other pool work,
    /// a connect to a running server included, by 2 s.
    /// </summary>
    private static async Task ConnectAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        while (!await Task.Run(() => TryConnect(pipe), ct).ConfigureAwait(false))
        {
            await Task.Delay(ConnectRetryDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One try; false when the pipe is missing or all its instances are busy.</summary>
    private static bool TryConnect(NamedPipeClientStream pipe)
    {
        try
        {
            pipe.Connect(0);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public async Task<TResult> CallAsync<TResult>(
        string method,
        object? parameters = null,
        CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var paramsElement = parameters is null
            ? (JsonElement?)null
            : JsonSerializer.SerializeToElement(parameters, RpcJson.Options);
        var req = new RpcRequest("2.0", id, method, paramsElement);
        var reqJson = JsonSerializer.Serialize(req, RpcJson.Options);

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

        return result.Deserialize<TResult>(RpcJson.Options)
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
                    line = await _lines.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException)
                {
                    // Includes LineTooLongException: the stream cannot be
                    // resynchronised, so the connection is finished.
                    break;
                }

                if (line is null)
                {
                    break;
                }

                Dispatch(line);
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

    /// <summary>
    /// Route one inbound line. A line that is not valid JSON-RPC is counted
    /// and skipped; it must not end the read loop, or every later response
    /// and notification on this connection would be lost.
    /// </summary>
    private void Dispatch(string line)
    {
        try
        {
            // Notifications have no "id"; peek to decide.
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var hasId = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("id", out var idProp)
                && idProp.ValueKind != JsonValueKind.Null;

            if (hasId)
            {
                var resp = root.Deserialize<RpcResponse>(RpcJson.Options);
                if (resp?.Id is { } id && _pending.TryRemove(id, out var tcs))
                {
                    tcs.TrySetResult(resp);
                }
            }
            else
            {
                var req = root.Deserialize<RpcRequest>(RpcJson.Options);
                if (req?.Method is not null)
                {
                    try
                    {
                        NotificationReceived?.Invoke(this, new RpcNotificationEventArgs(req.Method, req.Params));
                    }
                    catch { /* subscriber errors must not break the read loop */ }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            Interlocked.Increment(ref _malformedLines);
        }
    }

    /// <summary>Inbound lines skipped because they were not valid JSON-RPC.</summary>
    internal int MalformedLines => Volatile.Read(ref _malformedLines);

    public async ValueTask DisposeAsync()
    {
        _readCts.Cancel();
        try { await _readLoop.ConfigureAwait(false); } catch { }
        _reader.Dispose();
        try
        {
            // Disposing flushes, which throws once the server has closed
            // its end. Nothing is buffered (AutoFlush), so there is nothing
            // to lose, and throwing here would hide the caller's own error.
            _writer.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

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
