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
    // MWB has one port setting, TcpPort (PowerToys settings default 15100,
    // MouseWithoutBordersProperties.TCPPort). Its main channel listens on
    // TcpPort + 1 and dials the peer's TcpPort + 1; TcpPort itself is the
    // clipboard server, which never answers a control handshake
    // (MouseWithoutBorders SocketStuff: TcpServer(TcpPort + 1) for
    // messages, TcpServer(TcpPort) for the clipboard).
    private const int MwbBasePort = 15100;
    private const int MwbControlPort = MwbBasePort + 1;

    // Fallback order after the preferred scheme: newest first, which is
    // also strongest first (0.103 authenticates every record, 0.101 derives a
    // per-connection key).
    private static readonly MwbCompat[] FallbackOrder =
        [MwbCompat.PowerToysAuthenticated, MwbCompat.PowerToysSalted, MwbCompat.PowerToys, MwbCompat.Garage];

    /// <summary>
    /// The (port, scheme) pairs to try, in order, for an outbound peer.
    /// The first uses <c>entry.Compat</c> (or <paramref name="defaultCompat"/>).
    /// With <c>entry.Compat</c> unset every other scheme follows, since the
    /// dialling side cannot detect the scheme — it must speak first.
    /// </summary>
    /// <remarks>
    /// The declared port is the peer's control port, as the App enters it
    /// (default 15101). The one exception is 15100, MWB's default base port
    /// as its settings page shows it: that is the clipboard server, so it
    /// is dialled as 15101. Other ports are dialled as declared; a custom
    /// MWB base port must be entered as base + 1.
    /// </remarks>
    public static IReadOnlyList<LegacyConnectionCandidate> BuildCandidates(
        LegacyOutboundPeer entry, MwbCompat defaultCompat)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var port = ControlPort(entry.Port);
        var preferredCompat = entry.Compat ?? defaultCompat;
        var list = new List<LegacyConnectionCandidate> { new(port, preferredCompat) };
        if (entry.Compat is null)
        {
            list.AddRange(FallbackOrder
                .Where(c => c != preferredCompat)
                .Select(c => new LegacyConnectionCandidate(port, c)));
        }

        return list;
    }

    /// <summary>The port to dial for a declared legacy peer port.</summary>
    internal static int ControlPort(int declaredPort) =>
        declaredPort == MwbBasePort ? MwbControlPort : declaredPort;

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
