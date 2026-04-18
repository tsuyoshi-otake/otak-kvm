using System.Text.Json.Serialization;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// JSON-RPC 2.0 request envelope. Used for both method calls (id set)
/// and notifications (id null).
/// </summary>
public sealed record RpcRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] int? Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] System.Text.Json.JsonElement? Params);

/// <summary>
/// JSON-RPC 2.0 response envelope. Exactly one of <see cref="Result"/>
/// or <see cref="Error"/> is set.
/// </summary>
public sealed record RpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] int? Id,
    [property: JsonPropertyName("result")] System.Text.Json.JsonElement? Result,
    [property: JsonPropertyName("error")] RpcError? Error);

/// <summary>
/// JSON-RPC 2.0 error object.
/// </summary>
public sealed record RpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")] System.Text.Json.JsonElement? Data);

public static class RpcErrorCode
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
}
