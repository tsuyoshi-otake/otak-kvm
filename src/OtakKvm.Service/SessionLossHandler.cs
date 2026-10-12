using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// What the service does when a bridge session ends (wired to
/// <c>BridgeService.PeerDetached</c>).
/// </summary>
/// <remarks>
/// <para>
/// 1. If the dead session owned input and no live session with its id is
///    left, control comes back to this machine — otherwise every keystroke
///    keeps going to a peer that no longer exists. The owner check and the
///    return are one atomic step inside the switcher
///    (<c>MachineSwitcher.ReturnLocalIfUnreachable</c>): a late notice for a
///    session that was already replaced under the same id, or one racing a
///    switch to another machine, leaves the healthy owner alone. The router
///    has already dropped the peer when this runs, so a switch racing with
///    the drop is caught by the switcher's post-commit reachability re-check.
/// </para>
/// <para>
/// 2. An MWB peer that reconnected before its old session was reaped kept
///    the old matrix slot by name; placement is re-run for the live
///    same-name session so the slot points at an id that can be reached.
/// </para>
/// </remarks>
public sealed class SessionLossHandler
{
    private readonly Func<MachineId, bool> _returnLocalIfUnreachable;
    private readonly Func<IEnumerable<IPeer>> _livePeers;
    private readonly Action<IPeer> _placeInMatrix;
    private readonly ILogger _logger;

    /// <param name="returnLocalIfUnreachable">
    /// Atomically: if the given id owns input and has no live session, hand
    /// input back to this machine and return true; otherwise return false.
    /// </param>
    /// <param name="livePeers">Sessions still registered with the router.</param>
    /// <param name="placeInMatrix">Re-runs matrix placement for a session.</param>
    public SessionLossHandler(
        Func<MachineId, bool> returnLocalIfUnreachable,
        Func<IEnumerable<IPeer>> livePeers,
        Action<IPeer> placeInMatrix,
        ILogger? logger = null)
    {
        _returnLocalIfUnreachable = returnLocalIfUnreachable
            ?? throw new ArgumentNullException(nameof(returnLocalIfUnreachable));
        _livePeers = livePeers ?? throw new ArgumentNullException(nameof(livePeers));
        _placeInMatrix = placeInMatrix ?? throw new ArgumentNullException(nameof(placeInMatrix));
        _logger = logger ?? NullLogger.Instance;
    }

    public void OnPeerDetached(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);

        if (_returnLocalIfUnreachable(peer.Id))
        {
            _logger.LogWarning(
                KvmLogEvents.SessionLossReturn,
                "Session {PeerId} ('{Name}') dropped while owning input; control returned to this machine",
                peer.Id, peer.DisplayName);
        }

        foreach (var sibling in _livePeers())
        {
            if (sibling.Id != peer.Id
                && sibling.State != PeerState.Lost
                && string.Equals(sibling.DisplayName, peer.DisplayName, StringComparison.OrdinalIgnoreCase))
            {
                _placeInMatrix(sibling);
            }
        }
    }
}
