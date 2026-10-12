using System.Net;
using System.Net.Sockets;

namespace OtakKvm.Transport.Legacy.Server;

/// <summary>
/// Listening sockets for the MWB ports (control and clipboard), so both
/// listeners reach the same clients.
/// </summary>
internal static class LegacyListener
{
    /// <summary>
    /// A listener for <paramref name="endpoint"/>. On the IPv6 wildcard it
    /// is dual-mode: IPv4 clients arrive too, as IPv4-mapped addresses, so
    /// a peer whose name resolves only to IPv6 can still reach this host.
    /// </summary>
    public static TcpListener Create(IPEndPoint endpoint)
    {
        var listener = new TcpListener(endpoint);
        if (endpoint.Address.Equals(IPAddress.IPv6Any))
        {
            listener.Server.DualMode = true;
        }

        return listener;
    }

    /// <summary>
    /// The address a client really has: a dual-mode listener reports an IPv4
    /// client as <c>::ffff:a.b.c.d</c>, which IPv4 rules such as the
    /// same-subnet policy must see as plain IPv4.
    /// </summary>
    public static IPAddress ClientAddress(IPEndPoint remote) =>
        remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
}
