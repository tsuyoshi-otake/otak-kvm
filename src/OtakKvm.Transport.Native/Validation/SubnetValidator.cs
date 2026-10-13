using System.Net;
using System.Net.NetworkInformation;

namespace OtakKvm.Transport.Native.Validation;

/// <summary>
/// Validates that a remote peer lives on the same IP subnet as one of
/// the local NICs. MWB's equivalent is its "Same subnet only" policy —
/// a cheap network-level guardrail that catches bind-to-WAN mistakes
/// before the TLS handshake costs CPU.
/// </summary>
public static class SubnetValidator
{
    private static readonly LocalAddressSnapshot ThisMachine = LocalAddressSnapshot.ForThisMachine();

    /// <summary>
    /// True when <paramref name="remote"/> shares a prefix with at least
    /// one unicast address of <paramref name="localInterfaces"/>, over
    /// that address's <see cref="UnicastIPAddressInformation.PrefixLength"/>.
    /// An IPv4-mapped IPv6 remote is compared as IPv4. An IPv6 link-local
    /// remote matches only a local link-local address with the same scope
    /// id (the interface the peer reached us on).
    /// </summary>
    public static bool IsSameSubnet(
        IPAddress remote,
        IEnumerable<UnicastIPAddressInformation> localInterfaces)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(localInterfaces);

        // A dual-mode socket reports an IPv4 peer as ::ffff:a.b.c.d (the
        // MWB TCP listeners do; QUIC reports plain IPv4).
        if (remote.IsIPv4MappedToIPv6)
        {
            remote = remote.MapToIPv4();
        }

        // Every link uses the same fe80::/64 prefix, so the prefix says
        // nothing about which link a peer is on; its scope id names the
        // interface. Without one the link is unknown: reject.
        if (remote.IsIPv6LinkLocal)
        {
            return remote.ScopeId != 0 && localInterfaces.Any(local =>
                local.Address.IsIPv6LinkLocal
                && local.Address.ScopeId == remote.ScopeId);
        }

        foreach (var local in localInterfaces)
        {
            if (local.Address.AddressFamily == remote.AddressFamily
                && SharesPrefix(remote, local.Address, local.PrefixLength))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compares with the unicast addresses of this machine's active NICs.
    /// The list is enumerated once and kept until Windows reports a
    /// network change. Returns true if the machine has no active NICs
    /// (cannot decide → allow, matching MWB's fail-open behaviour on
    /// machines without network connectivity).
    /// </summary>
    public static bool IsSameSubnet(IPAddress remote) => IsSameSubnet(remote, ThisMachine);

    internal static bool IsSameSubnet(IPAddress remote, LocalAddressSnapshot locals)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(locals);

        var unicast = locals.Get();
        return unicast.Length == 0 || IsSameSubnet(remote, unicast);
    }

    /// <summary>
    /// True when the first <paramref name="prefixLength"/> bits of two
    /// addresses of the same family are equal. A prefix length outside 1
    /// to the address size carries no subnet (a /0 would match the whole
    /// internet): no match.
    /// </summary>
    private static bool SharesPrefix(IPAddress remote, IPAddress local, int prefixLength)
    {
        var remoteBytes = remote.GetAddressBytes();
        var localBytes = local.GetAddressBytes();
        if (prefixLength < 1 || prefixLength > remoteBytes.Length * 8)
        {
            return false;
        }

        var wholeBytes = prefixLength / 8;
        for (var i = 0; i < wholeBytes; i++)
        {
            if (remoteBytes[i] != localBytes[i])
            {
                return false;
            }
        }

        var leftoverBits = prefixLength % 8;
        if (leftoverBits == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - leftoverBits));
        return (remoteBytes[wholeBytes] & mask) == (localBytes[wholeBytes] & mask);
    }
}
