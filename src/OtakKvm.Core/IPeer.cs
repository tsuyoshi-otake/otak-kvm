using System.Threading.Channels;

namespace OtakKvm.Core;

/// <summary>
/// Abstract connection to one remote machine. Concrete implementations live in
/// OtakKvm.Transport.Native and OtakKvm.Transport.Legacy; the rest of the
/// system manipulates peers exclusively through this interface so the bridge
/// code stays transport-agnostic.
/// </summary>
public interface IPeer : IAsyncDisposable
{
    MachineId Id { get; }

    string DisplayName { get; }

    PeerKind Kind { get; }

    PeerState State { get; }

    /// <summary>
    /// Remote IP endpoint (<c>address:port</c>) of the transport connection,
    /// or null when unknown. Diagnostics only.
    /// </summary>
    string? RemoteEndpoint => null;

    /// <summary>Which side opened the connection. Diagnostics only.</summary>
    PeerDirection Direction => PeerDirection.Unknown;

    event Action<IPeer, PeerState>? StateChanged;

    /// <summary>
    /// Channel of events received from this peer. Completed when the peer is
    /// disposed.
    /// </summary>
    ChannelReader<InputEvent> Incoming { get; }

    /// <summary>
    /// Queue <paramref name="evt"/> for this peer and return without waiting
    /// for the network: the returned task should already be complete, or
    /// faulted when the session has ended. <see cref="PacketRouter"/> skips a
    /// peer whose send has not completed until it does (#20).
    /// </summary>
    ValueTask SendAsync(InputEvent evt, CancellationToken ct);

    /// <summary>
    /// Force a reconnect. Transports also trigger this automatically on
    /// heartbeat timeout or system resume; manual calls come from the UI.
    /// </summary>
    Task ReconnectAsync(CancellationToken ct);
}
