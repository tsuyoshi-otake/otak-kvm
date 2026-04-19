using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OtakKvm.Transport.Native.Validation;

/// <summary>
/// Validates that a remote peer lives on the same IP subnet as one of
/// the local NICs. MWB's equivalent is its "Same subnet only" policy —
/// a cheap network-level guardrail that catches bind-to-WAN mistakes
/// before the TLS handshake costs CPU.
/// </summary>
public static class SubnetValidator
{
    /// <summary>
    /// True when <paramref name="remote"/> shares a /CIDR with at least
    /// one unicast address of <paramref name="localInterfaces"/>.
    /// </summary>
    public static bool IsSameSubnet(
        IPAddress remote,
        IEnumerable<UnicastIPAddressInformation> localInterfaces)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(localInterfaces);

        // IPv6 link-local: compare scope
        if (remote.IsIPv6LinkLocal)
        {
            return localInterfaces.Any(ip =>
                ip.Address.AddressFamily == AddressFamily.InterNetworkV6
                && ip.Address.IsIPv6LinkLocal);
        }

        foreach (var local in localInterfaces)
        {
            if (local.Address.AddressFamily != remote.AddressFamily)
            {
                continue;
            }

            if (Matches(remote, local.Address, local.IPv4Mask))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Convenience: enumerate active NICs and delegate to
    /// <see cref="IsSameSubnet(IPAddress, IEnumerable{UnicastIPAddressInformation})"/>.
    /// Returns true if the machine has no active NICs (cannot decide →
    /// allow, matching MWB's fail-open behaviour on machines without
    /// network connectivity).
    /// </summary>
    public static bool IsSameSubnet(IPAddress remote)
    {
        var unicast = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Where(ua => !IPAddress.IsLoopback(ua.Address))
            .ToArray();

        if (unicast.Length == 0)
        {
            return true;
        }

        return IsSameSubnet(remote, unicast);
    }

    private static bool Matches(IPAddress remote, IPAddress local, IPAddress? mask)
    {
        if (mask is null)
        {
            // IPv6: no mask in UnicastIPAddressInformation; treat as /64.
            if (remote.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            return remote.GetAddressBytes().Take(8)
                .SequenceEqual(local.GetAddressBytes().Take(8));
        }

        var maskBytes = mask.GetAddressBytes();
        var remoteBytes = remote.GetAddressBytes();
        var localBytes = local.GetAddressBytes();
        if (maskBytes.Length != remoteBytes.Length
            || maskBytes.Length != localBytes.Length)
        {
            return false;
        }

        for (var i = 0; i < maskBytes.Length; i++)
        {
            if ((remoteBytes[i] & maskBytes[i]) != (localBytes[i] & maskBytes[i]))
            {
                return false;
            }
        }

        return true;
    }
}
