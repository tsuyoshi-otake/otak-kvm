using System.Net;

namespace OtakKvm.Core.Diagnostics;

/// <summary>
/// Text form of a peer's remote endpoint for log lines. A dual-stack listener
/// reports an IPv4 peer as <c>[::ffff:10.0.0.2]:51234</c>; logs show it as
/// <c>10.0.0.2:51234</c> so a search for the address finds the line.
/// </summary>
public static class EndpointText
{
    /// <summary><c>address:port</c> (IPv6 in brackets), or null for a null endpoint.</summary>
    public static string? Format(EndPoint? endpoint) => endpoint switch
    {
        null => null,
        IPEndPoint { Address.IsIPv4MappedToIPv6: true } mapped =>
            new IPEndPoint(mapped.Address.MapToIPv4(), mapped.Port).ToString(),
        _ => endpoint.ToString(),
    };
}
