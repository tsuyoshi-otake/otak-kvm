using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>How both ends of the pipe write and read JSON.</summary>
internal static class RpcJson
{
    /// <remarks>
    /// The relaxed encoder keeps the '+' of base64 as one character. The
    /// default one writes six for it, so the length of a clipboard image
    /// would depend on its bytes and could pass
    /// <see cref="BoundedLineReader.DefaultMaxLineChars"/>.
    /// </remarks>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
