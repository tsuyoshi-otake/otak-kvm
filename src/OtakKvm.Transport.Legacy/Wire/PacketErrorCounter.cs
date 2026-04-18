namespace OtakKvm.Transport.Legacy.Wire;

/// <summary>
/// Tracks consecutive invalid-packet counts. Per MWB's behavior
/// (<c>SocketStuff.cs:1331-1365</c>), the socket is closed after <b>5</b>
/// consecutive invalid packets; a handshake is abandoned after <b>10</b>
/// invalid packets before first valid <c>HandshakeAck</c>.
/// </summary>
public sealed class PacketErrorCounter
{
    public const int MaxPostTrustErrors = 5;
    public const int MaxPreTrustErrors = 10;

    public int Consecutive { get; private set; }

    public bool HandshakeCompleted { get; private set; }

    public int Threshold => HandshakeCompleted ? MaxPostTrustErrors : MaxPreTrustErrors;

    public void MarkValidPacket()
    {
        Consecutive = 0;
    }

    public void MarkHandshakeCompleted()
    {
        HandshakeCompleted = true;
        Consecutive = 0;
    }

    /// <summary>
    /// Record an invalid packet. Returns <see langword="true"/> if the
    /// consecutive-error threshold for the current phase has been reached,
    /// signaling the caller to close the socket.
    /// </summary>
    public bool MarkInvalidPacket()
    {
        Consecutive++;
        return Consecutive >= Threshold;
    }

    public void Reset()
    {
        Consecutive = 0;
        HandshakeCompleted = false;
    }
}
