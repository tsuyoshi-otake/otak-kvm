using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// Counterpart to <see cref="NdjsonRpcServer"/>: opens a client pipe,
/// sends a request, and reads the matching response. Not thread-safe;
/// callers should serialize calls or use one client per caller.
/// </summary>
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
    private int _nextId;

    private NdjsonRpcClient(string pipeName, NamedPipeClientStream pipe)
    {
        _pipeName = pipeName;
        _pipe = pipe;
        _reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    public string PipeName => _pipeName;

    /// <summary>
    /// Connect to a local named pipe by name.
    /// </summary>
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
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (connectTimeout is { } to)
        {
            timeoutCts.CancelAfter(to);
        }

        try
        {
            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        return new NdjsonRpcClient(pipeName, pipe);
    }

    /// <summary>
    /// Issue a JSON-RPC 2.0 request and return the typed result.
    /// </summary>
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
        await _writer.WriteLineAsync(reqJson.AsMemory(), ct).ConfigureAwait(false);

        var line = await _reader.ReadLineAsync(ct).ConfigureAwait(false)
            ?? throw new IOException("IPC server closed the pipe.");
        var resp = JsonSerializer.Deserialize<RpcResponse>(line, Options)
            ?? throw new InvalidDataException("IPC server sent null response.");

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

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _writer.Dispose();
        _pipe.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Thrown when the server returns a JSON-RPC 2.0 error response.
/// </summary>
public sealed class RpcException : Exception
{
    public RpcException(int code, string message) : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}
