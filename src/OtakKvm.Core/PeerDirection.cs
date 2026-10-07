namespace OtakKvm.Core;

/// <summary>
/// Which side opened the transport connection. Diagnostics only: it never
/// changes routing or attach behaviour.
/// </summary>
public enum PeerDirection
{
    /// <summary>The transport did not say.</summary>
    Unknown,

    /// <summary>The remote machine dialled this host (accepted by a listener).</summary>
    Inbound,

    /// <summary>This host dialled the remote machine (reconnector / client).</summary>
    Outbound,
}
