using System.Net;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service;

/// <summary>
/// Which MWB encryption scheme(s) this host uses when it dials a legacy
/// peer. Accepted connections need no plan: the listeners detect the
/// scheme from the client's first bytes (<see cref="MwbSecureStreams.AcceptAsync"/>).
/// </summary>
public static class LegacyCompatPlanner
{
    private const int GarageDefaultPort = 15101;
    private const int PowerToysDefaultPort = 15100;

    // Fallback order after the preferred scheme: newest first, which is
    // also strongest first (PowerToys 0.101+ derives a per-connection key).
    private static readonly MwbCompat[] FallbackOrder =
        [MwbCompat.PowerToysSalted, MwbCompat.PowerToys, MwbCompat.Garage];

    /// <summary>
    /// The (port, scheme) pairs to try, in order, for an outbound peer.
    /// The first is the declared port with <c>entry.Compat</c> (or
    /// <paramref name="defaultCompat"/>). With <c>entry.Compat</c> unset
    /// every other scheme is tried on that port too, since the dialling
    /// side cannot detect the scheme — it must speak first. When the port
    /// is one of MWB's two well-known defaults the other default is
    /// tried as well.
    /// </summary>
    public static IReadOnlyList<LegacyConnectionCandidate> BuildCandidates(
        LegacyOutboundPeer entry, MwbCompat defaultCompat)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var preferredCompat = entry.Compat ?? defaultCompat;
        var compatsToTry = new List<MwbCompat> { preferredCompat };
        if (entry.Compat is null)
        {
            compatsToTry.AddRange(FallbackOrder.Where(c => c != preferredCompat));
        }

        var ports = new List<int> { entry.Port };
        var wellKnown = new[] { GarageDefaultPort, PowerToysDefaultPort };
        if (wellKnown.Contains(entry.Port))
        {
            ports.AddRange(wellKnown.Where(alt => alt != entry.Port));
        }

        // Dedup (port, compat) pairs while preserving insertion order so
        // the user-declared combo stays first.
        var seen = new HashSet<LegacyConnectionCandidate>();
        var list = new List<LegacyConnectionCandidate>();
        foreach (var port in ports)
        {
            foreach (var compat in compatsToTry)
            {
                var cand = new LegacyConnectionCandidate(port, compat);
                if (seen.Add(cand))
                {
                    list.Add(cand);
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Scheme for a one-off file upload to <paramref name="target"/>: the
    /// scheme of an established control connection with that address
    /// (dialled or accepted — both prove what the peer speaks), else
    /// <paramref name="fallback"/>.
    /// </summary>
    /// <param name="connections">Remote endpoint text
    /// (<c>address:port</c>, as <see cref="OtakKvm.Core.IPeer.RemoteEndpoint"/>)
    /// and scheme of each live legacy connection.</param>
    public static MwbCompat ForUpload(
        IEnumerable<(string? RemoteEndpoint, MwbCompat Compat)> connections,
        IPAddress target,
        MwbCompat fallback)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(target);

        var wanted = Normalize(target);
        foreach (var (remoteEndpoint, compat) in connections)
        {
            if (IPEndPoint.TryParse(remoteEndpoint ?? string.Empty, out var endpoint)
                && Normalize(endpoint.Address).Equals(wanted))
            {
                return compat;
            }
        }

        return fallback;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
