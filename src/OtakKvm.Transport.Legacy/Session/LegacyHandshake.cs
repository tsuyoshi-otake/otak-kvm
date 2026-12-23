using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Outcome of a handshake attempt. On <see cref="Outcome"/> ==
/// <see cref="HandshakeOutcome.Ok"/> the remote peer's <see cref="RemoteId"/>
/// and <see cref="RemoteName"/> are filled in.
/// </summary>
public readonly record struct HandshakeResult(
    HandshakeOutcome Outcome,
    MachineId RemoteId,
    string? RemoteName,
    string? ErrorDetail);

public enum HandshakeOutcome
{
    Ok,
    PeerClosed,
    TooManyInvalidPackets,
    NonceMismatch,
    Cancelled,

    /// <summary>
    /// A peer that proved the security code did not say who it is: something
    /// other than a Handshake, a reserved machine id, or no name
    /// (<see cref="MwbCompat.PowerToysAuthenticated"/> only).
    /// </summary>
    InvalidIdentification,

    /// <summary>
    /// The peer's Handshake carried this host's own machine id or nonces:
    /// this host's own packets came back (an echoing endpoint, or a relay
    /// between this host's client and server), not another machine (#33).
    /// </summary>
    Reflected,
}

/// <summary>
/// Learns who is at the other end of a control connection. Up to PowerToys
/// 0.102: 10 Handshake packets with random nonces, then verify the server's
/// HandshakeAck contains bit-inverted nonces. From PowerToys 0.103, whose
/// streams already proved the security code: one Handshake packet each way.
/// See docs/PROTOCOL-LEGACY.md §10 and MWB <c>SocketStuff.cs:1089-1450</c>.
/// </summary>
public static class LegacyHandshake
{
    private const int HandshakeRepeats = 10;
    private const int PreTrustErrorLimit = PacketErrorCounter.MaxPreTrustErrors;

    /// <summary>The 15101 control connection, for <see cref="MwbSecureStreams"/>.</summary>
    public static MwbChannel Channel { get; } = new(Purpose: 0, IsHandshakeFrameHead);

    /// <summary>
    /// <see cref="Crypto.MwbFirstPacketValidator"/> for the 15101 control
    /// channel: MWB, PowerToys and this class all open with a
    /// <see cref="LegacyPackageType.Handshake"/> packet stamped with the
    /// session magic and checksum (type, 16 magic bits and checksum: a
    /// wrong key passes with probability about 2^-32).
    /// </summary>
    public static bool IsHandshakeFrameHead(ReadOnlySpan<byte> packetHead, uint magic) =>
        packetHead.Length >= LegacyDATA.SmallSize
        && packetHead[0] == (byte)LegacyPackageType.Handshake
        && PackageHeader.Validate(packetHead, magic);

    /// <summary>
    /// The handshake <paramref name="streams"/>' scheme calls for, on either
    /// side of a connection whose streams have just been set up.
    /// </summary>
    public static Task<HandshakeResult> PerformAsync(
        MwbSecureStreams streams,
        MachineId selfId,
        string selfMachineName,
        PeerDirection direction,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var reader = new LegacyFrameReader(streams.DecryptStream, streams.Magic);
        var writer = new LegacyFrameWriter(streams.EncryptStream, streams.Magic);
        if (streams.Compat == MwbCompat.PowerToysAuthenticated)
        {
            return IdentifyAsync(reader, writer, selfId, selfMachineName, ct);
        }

        return direction == PeerDirection.Outbound
            ? PerformClientAsync(reader, writer, selfId, selfMachineName, ct)
            : PerformServerAsync(reader, writer, selfId, selfMachineName, ct);
    }

    /// <summary>
    /// PowerToys 0.103's exchange (<c>SocketStuff.OpenMessageConnection</c>),
    /// the same on both sides: send one Handshake with our id and name, read
    /// the peer's. There is no HandshakeAck, and PowerToys closes a connection
    /// that brings another Handshake later.
    /// </summary>
    internal static async Task<HandshakeResult> IdentifyAsync(
        LegacyFrameReader reader,
        LegacyFrameWriter writer,
        MachineId selfId,
        string selfMachineName,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrEmpty(selfMachineName);

        var hello = new LegacyDATA { Type = LegacyPackageType.Handshake, Src = selfId.Value };
        hello.WriteMachineName(selfMachineName);
        FrameReadResult frame;
        try
        {
            await writer.WriteAsync(hello, ct).ConfigureAwait(false);
            frame = await reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new HandshakeResult(HandshakeOutcome.Cancelled, default, null, "cancelled");
        }

        if (frame.Outcome is FrameReadOutcome.EndOfStream or FrameReadOutcome.TruncatedFrame)
        {
            return new HandshakeResult(HandshakeOutcome.PeerClosed, default, null, frame.Outcome.ToString());
        }

        if (frame.Outcome != FrameReadOutcome.Valid || frame.Packet.Type != LegacyPackageType.Handshake)
        {
            return new HandshakeResult(HandshakeOutcome.InvalidIdentification, default, null,
                $"expected a Handshake, got {(frame.Outcome == FrameReadOutcome.Valid ? frame.Packet.Type : frame.Outcome)}");
        }

        var peerId = new MachineId(frame.Packet.Src);
        var peerName = frame.Packet.ReadMachineName();
        if (peerId.Value is (uint)LegacyIdReserved.None or (uint)LegacyIdReserved.All
            || string.IsNullOrWhiteSpace(peerName))
        {
            return new HandshakeResult(HandshakeOutcome.InvalidIdentification, default, null,
                "the peer's Handshake carried no usable machine id or name");
        }

        return peerId == selfId
            ? new HandshakeResult(HandshakeOutcome.Reflected, default, null,
                "peer Handshake carried this host's own machine id")
            : new HandshakeResult(HandshakeOutcome.Ok, peerId, peerName, null);
    }

    /// <summary>
    /// Client-side handshake. MWB is symmetric: both sides open by sending
    /// 10 Handshake packets with random <c>Machine1..4</c> nonces, and
    /// whichever side reads a peer Handshake first answers it with a
    /// <see cref="LegacyPackageType.HandshakeAck"/> carrying bit-inverted
    /// nonces (<c>SocketStuff.cs:1291-1299, 1371-1395</c>). The caller is
    /// "done" once it has verified its OWN Ack — the peer's Ack confirmation
    /// travels back on their side in parallel.
    /// </summary>
    public static Task<HandshakeResult> PerformClientAsync(
        LegacyFrameReader reader,
        LegacyFrameWriter writer,
        MachineId selfId,
        string selfMachineName,
        CancellationToken ct = default)
        => RunSymmetricAsync(reader, writer, selfId, selfMachineName, clientSide: true, ct);

    /// <summary>
    /// Server-side handshake. Same mechanism as <see cref="PerformClientAsync"/> —
    /// we also send our 10 Handshake nonces proactively, and answer any peer
    /// Handshake we see before our own Ack returns.
    /// </summary>
    public static Task<HandshakeResult> PerformServerAsync(
        LegacyFrameReader reader,
        LegacyFrameWriter writer,
        MachineId selfId,
        string selfMachineName,
        CancellationToken ct = default)
        => RunSymmetricAsync(reader, writer, selfId, selfMachineName, clientSide: false, ct);

    private static async Task<HandshakeResult> RunSymmetricAsync(
        LegacyFrameReader reader,
        LegacyFrameWriter writer,
        MachineId selfId,
        string selfMachineName,
        bool clientSide,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrEmpty(selfMachineName);

        Span<byte> nonceBytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(nonceBytes);
        uint n1 = MemoryMarshal.Read<uint>(nonceBytes);
        uint n2 = MemoryMarshal.Read<uint>(nonceBytes[4..]);
        uint n3 = MemoryMarshal.Read<uint>(nonceBytes[8..]);
        uint n4 = MemoryMarshal.Read<uint>(nonceBytes[12..]);

        var handshake = new LegacyDATA
        {
            Type = LegacyPackageType.Handshake,
            Id = 0,
            Src = selfId.Value,
            Des = 0,
            Machine1 = n1,
            Machine2 = n2,
            Machine3 = n3,
            Machine4 = n4,
        };
        handshake.WriteMachineName(selfMachineName);

        for (var i = 0; i < HandshakeRepeats; i++)
        {
            await writer.WriteAsync(handshake, ct).ConfigureAwait(false);
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);

        uint expected1 = ~n1;
        uint expected2 = ~n2;
        uint expected3 = ~n3;
        uint expected4 = ~n4;

        // MWB fills its Handshake with random bytes (MainTCPRoutine:
        // RandomNumberGenerator.GetBytes), so the Src of a Handshake is only
        // a fallback for a peer whose Ack carries no id (#46).
        uint handshakeSrc = 0;
        string? handshakeName = null;

        var errors = 0;
        while (errors < PreTrustErrorLimit)
        {
            FrameReadResult frame;
            try
            {
                frame = await reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new HandshakeResult(HandshakeOutcome.Cancelled, default, null, "cancelled");
            }

            switch (frame.Outcome)
            {
                case FrameReadOutcome.EndOfStream:
                case FrameReadOutcome.TruncatedFrame:
                    return new HandshakeResult(HandshakeOutcome.PeerClosed, default, null, frame.Outcome.ToString());
                case FrameReadOutcome.InvalidMagic:
                case FrameReadOutcome.InvalidChecksum:
                    errors++;
                    continue;
            }

            // The MWB main loop responds to every inbound Handshake with an
            // Ack containing bit-inverted nonces. Do the same — MWB relies
            // on our Ack to complete its side of the handshake.
            if (frame.Packet.Type == LegacyPackageType.Handshake)
            {
                // Both directions are keyed by the same code, so an endpoint
                // that echoes this host's bytes back (a salted header too)
                // makes them decrypt fine; never take them for another machine.
                if ((frame.Packet.Src != 0 && frame.Packet.Src == selfId.Value)
                    || (frame.Packet.Machine1 == n1 && frame.Packet.Machine2 == n2
                        && frame.Packet.Machine3 == n3 && frame.Packet.Machine4 == n4))
                {
                    return new HandshakeResult(HandshakeOutcome.Reflected, default, null,
                        "peer Handshake carried this host's own machine id or nonces");
                }

                if (handshakeSrc == 0 && frame.Packet.Src != 0)
                {
                    handshakeSrc = frame.Packet.Src;
                    handshakeName = frame.Packet.ReadMachineName();
                }

                // MWB's MainTCPRoutine sets Src = ID.NONE on its Ack, but
                // TcpSend replaces ID.NONE with Common.MachineID before
                // sending, so the Ack carries the sender's real id. MWB keeps
                // that Src as the socket's machine id and sends targeted
                // packets only to sockets with the target's id (#46).
                var ack = new LegacyDATA
                {
                    Type = LegacyPackageType.HandshakeAck,
                    Id = 0,
                    Src = selfId.Value,
                    Des = frame.Packet.Src,
                    Machine1 = ~frame.Packet.Machine1,
                    Machine2 = ~frame.Packet.Machine2,
                    Machine3 = ~frame.Packet.Machine3,
                    Machine4 = ~frame.Packet.Machine4,
                };
                ack.WriteMachineName(selfMachineName);

                await writer.WriteAsync(ack, ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
                continue;
            }

            if (frame.Packet.Type != LegacyPackageType.HandshakeAck)
            {
                // Tolerate stray non-handshake traffic (MWB sometimes sends
                // Hello/Heartbeat interleaved) up to the pre-trust error cap.
                errors++;
                continue;
            }

            if (frame.Packet.Machine1 != expected1
                || frame.Packet.Machine2 != expected2
                || frame.Packet.Machine3 != expected3
                || frame.Packet.Machine4 != expected4)
            {
                return new HandshakeResult(HandshakeOutcome.NonceMismatch, default, null,
                    "HandshakeAck nonces did not match bit-inverted originals; wrong security code?");
            }

            // otak-kvm up to 0.1.7 answered with Src 0 and real ids in its
            // Handshake; MWB is the other way round.
            var peerId = new MachineId(frame.Packet.Src != 0 ? frame.Packet.Src : handshakeSrc);
            var ackName = frame.Packet.ReadMachineName();
            var peerName = ackName.Length > 0 ? ackName : handshakeName;

            if (peerId.Value != 0 && peerId == selfId)
            {
                return new HandshakeResult(HandshakeOutcome.Reflected, default, null,
                    "HandshakeAck carried this host's own machine id");
            }

            return new HandshakeResult(HandshakeOutcome.Ok, peerId, peerName, null);
        }

        var role = clientSide ? "client" : "server";
        return new HandshakeResult(HandshakeOutcome.TooManyInvalidPackets, default, null,
            $"{role}: received {errors} invalid frames before HandshakeAck");
    }
}
