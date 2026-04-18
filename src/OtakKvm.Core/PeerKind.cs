namespace OtakKvm.Core;

public enum PeerKind
{
    /// <summary>otak-kvm native (QUIC + X25519).</summary>
    Native,

    /// <summary>Mouse Without Borders compatible peer (TCP + MWB AES).</summary>
    Legacy,
}

public enum PeerState
{
    /// <summary>Seen via discovery but not yet handshaking.</summary>
    Discovered,

    /// <summary>Handshake in progress.</summary>
    Handshaking,

    /// <summary>Fully connected, traffic flowing.</summary>
    Connected,

    /// <summary>
    /// Connection is up but impaired (partial capability, stale heartbeat).
    /// Events are still routed but UI should warn.
    /// </summary>
    Degraded,

    /// <summary>Connection lost, reconnect loop running.</summary>
    Lost,
}
