using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// One peer session as the health snapshot reports it. Ids are preformatted
/// (<c>0x1A2B3C4D</c>) so the JSON carries a plain string, not a nested struct.
/// </summary>
public sealed record PeerHealth(
    string Id,
    string Name,
    PeerKind Kind,
    PeerState State,
    PeerDirection Direction,
    string? Endpoint)
{
    public override string ToString() => $"{Name}[{Id} {Kind}/{State}/{Direction}]";
}

/// <summary>One occupied matrix cell. <paramref name="Name"/> is the last display name stored for it.</summary>
public sealed record MatrixSlotHealth(int X, int Y, string Id, string? Name)
{
    public override string ToString() => $"({X},{Y})={Id}{(Name is null ? string.Empty : $"'{Name}'")}";
}

/// <summary>
/// One configured outbound link as the health snapshot reports it (#14).
/// The failure message stays out to keep the line short; the dialler logs it
/// when it fails.
/// </summary>
public sealed record LinkHealth(
    string Target,
    string Transport,
    LinkPhase Phase,
    LinkErrorKind? Error,
    DateTimeOffset Since,
    int Attempts)
{
    /// <summary>Copy the parts of <paramref name="status"/> the health line carries.</summary>
    public static LinkHealth From(LinkStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new LinkHealth(status.Target, status.Transport, status.Phase, status.LastError?.Kind, status.Since, status.Attempts);
    }
}

/// <summary>Two or more live sessions that claim the same machine name.</summary>
public sealed record DuplicateSessionGroup(string Name, IReadOnlyList<PeerHealth> Sessions);

/// <summary>
/// Point-in-time view of what the service is doing: sessions, input owner,
/// matrix occupancy and the monotonic counters. Collected by
/// <see cref="Collect"/> and logged by <see cref="HealthReporter"/>.
/// </summary>
/// <param name="Self">This host's id.</param>
/// <param name="ActiveMachine">Machine that owns input (self when local, <see cref="MachineId.None"/> in ALL PC mode).</param>
/// <param name="Uptime">Time since the worker started.</param>
/// <param name="Peers">Sessions registered with the router, ordered by id.</param>
/// <param name="Matrix">Occupied matrix cells in reading order.</param>
/// <param name="Router">Router counters (cumulative since start).</param>
/// <param name="CommittedSwitches">Input-owner changes that stayed changed (cumulative).</param>
/// <param name="RefusedSwitchAttempts">Switch attempts that did not happen (cumulative; edge pushes without a neighbour count).</param>
/// <param name="Links">Configured outbound links in registration order (#14).</param>
/// <param name="Process">The process that runs the worker; a new id or start time is an agent restart.</param>
public sealed record HealthSnapshot(
    MachineId Self,
    MachineId ActiveMachine,
    TimeSpan Uptime,
    IReadOnlyList<PeerHealth> Peers,
    IReadOnlyList<MatrixSlotHealth> Matrix,
    RouterCounters Router,
    long CommittedSwitches,
    long RefusedSwitchAttempts,
    IReadOnlyList<LinkHealth> Links,
    AgentProcess Process)
{
    /// <summary>Number of occupied matrix cells.</summary>
    public int OccupiedSlots => Matrix.Count;

    /// <summary>Configured links that are not up.</summary>
    public int LinksDown => Links.Count(l => l.Phase != LinkPhase.Up);

    /// <summary>
    /// Names claimed by more than one live (not Lost) session, compared
    /// case-insensitively: sessions of one machine under different ids, which
    /// would both receive broadcast input. Before #46 an MWB peer's id came
    /// from the random Src of its Handshake, so its inbound and outbound
    /// sessions got different ids; two sessions under one id are a primary
    /// and its standby, and only the primary is in the router. Sessions
    /// without a name are never grouped.
    /// </summary>
    public IReadOnlyList<DuplicateSessionGroup> FindDuplicateSessions() =>
    [
        .. Peers
            .Where(p => p.State != PeerState.Lost && !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => new DuplicateSessionGroup(g.First().Name, [.. g])),
    ];

    /// <summary>Read the live state into a snapshot. Never mutates anything it reads.</summary>
    /// <param name="nameOf">Last stored display name of a matrix machine, or null.</param>
    /// <param name="links">The connection status registry's links.</param>
    public static HealthSnapshot Collect(
        PacketRouter router,
        MachineId activeMachine,
        MachineMatrix matrix,
        Func<MachineId, string?> nameOf,
        long committedSwitches,
        long refusedSwitchAttempts,
        TimeSpan uptime,
        IReadOnlyList<LinkStatus> links,
        AgentProcess process)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(nameOf);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(process);

        var peers = router.Peers
            .Select(p => new PeerHealth(
                p.Id.ToString(), p.DisplayName, p.Kind, p.State, p.Direction, p.RemoteEndpoint))
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ToArray();
        var slots = matrix.Slots
            .OrderBy(kvp => kvp.Key.Y)
            .ThenBy(kvp => kvp.Key.X)
            .Select(kvp => new MatrixSlotHealth(kvp.Key.X, kvp.Key.Y, kvp.Value.ToString(), nameOf(kvp.Value)))
            .ToArray();

        return new HealthSnapshot(
            router.SelfId,
            activeMachine,
            uptime,
            peers,
            slots,
            router.GetCounters(),
            committedSwitches,
            refusedSwitchAttempts,
            [.. links.Select(LinkHealth.From)],
            process);
    }
}
