using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// How a new session joins the bridge and the matrix, and what a failure of
/// either step does (#7). Both directions end the same way:
/// <list type="bullet">
/// <item>The bridge rejects the session (a live primary and a live standby
/// session with the same id are already attached; a second session becomes
/// the standby, #46): the session is closed, never left connected but
/// unrouted. An inbound one has no other owner and is disposed here; an
/// outbound one goes back to its reconnector, which disposes it and redials
/// after its backoff.</item>
/// <item>Matrix placement fails: logged, and the session stays. The session
/// routes input without a slot, <see cref="MatrixStore"/> updates the layout
/// in memory before it writes the file (the next change writes it again),
/// and placement runs again when the peer next connects.</item>
/// </list>
/// </summary>
internal sealed class PeerAttachment
{
    /// <summary>1007 Outcome: an inbound session was disposed.</summary>
    internal const string Disposed = nameof(Disposed);

    /// <summary>1007 Outcome: an outbound session went back to its reconnector.</summary>
    internal const string Redial = nameof(Redial);

    private readonly Action<IPeer, bool> _attach;
    private readonly Func<IPeer, PeerPlacement> _place;
    private readonly ILogger _logger;

    /// <param name="attach">Registers the session with the bridge; the flag
    /// is <c>disposeOnDetach</c>. Throws when the bridge rejects it.</param>
    /// <param name="place">Places the session in the matrix.</param>
    /// <param name="logger">Receives 1007, 1004, 4001 and 4003.</param>
    public PeerAttachment(Action<IPeer, bool> attach, Func<IPeer, PeerPlacement> place, ILogger logger)
    {
        _attach = attach ?? throw new ArgumentNullException(nameof(attach));
        _place = place ?? throw new ArgumentNullException(nameof(place));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// A session a reconnector dialled and owns. Throws when the bridge
    /// rejects it, so the reconnector disposes it and backs off.
    /// </summary>
    public void AttachOutbound(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        try
        {
            _attach(peer, false);
        }
        catch (Exception ex)
        {
            LogAttachFailed(peer, ex, Redial);
            throw;
        }

        PlaceInMatrix(peer);
    }

    /// <summary>
    /// A session a server accepted. The bridge owns it once attached and
    /// disposes it when it leaves the router; a rejected one is disposed
    /// here. Never throws, so one bad session cannot stop the accept loop.
    /// </summary>
    /// <returns>False when the bridge rejected the session.</returns>
    public async Task<bool> AttachInboundAsync(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        try
        {
            _attach(peer, true);
        }
        catch (Exception ex)
        {
            LogAttachFailed(peer, ex, Disposed);
            try
            {
                await peer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception disposeEx)
            {
                _logger.LogDebug(
                    KvmLogEvents.PeerDisposeFailed, disposeEx, "Dispose of rejected peer {PeerId} failed", peer.Id);
            }

            return false;
        }

        PlaceInMatrix(peer);
        return true;
    }

    /// <summary>
    /// Places the session in the matrix and logs where (4001). Never
    /// throws: a failure is 4003 and the session stays.
    /// </summary>
    public void PlaceInMatrix(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        PeerPlacement placement;
        try
        {
            placement = _place(peer);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.MatrixPlacementFailed,
                ex,
                "Matrix placement for {PeerId} '{Name}' failed; the session stays connected and is placed again when it next connects",
                peer.Id,
                peer.DisplayName);
            return;
        }

        var level = placement.Kind switch
        {
            PeerPlacementKind.Ignored or PeerPlacementKind.AlreadyPresent => LogLevel.Debug,
            PeerPlacementKind.NoRoom => LogLevel.Warning,
            _ => LogLevel.Information,
        };
        _logger.Log(
            level,
            KvmLogEvents.MatrixPlacement,
            "Matrix placement for {PeerId} '{Name}': {Placement} slot=({SlotX},{SlotY}) replaced={Replaced}",
            peer.Id,
            peer.DisplayName,
            placement.Kind,
            placement.X,
            placement.Y,
            placement.Replaced);
    }

    private void LogAttachFailed(IPeer peer, Exception ex, string outcome) =>
        _logger.LogWarning(
            KvmLogEvents.PeerAttachFailed,
            ex,
            "Bridge rejected {Kind} {Direction} peer {PeerId} '{Name}' ({Outcome}): {Error}",
            peer.Kind,
            peer.Direction,
            peer.Id,
            peer.DisplayName,
            outcome,
            ex.Message);
}
