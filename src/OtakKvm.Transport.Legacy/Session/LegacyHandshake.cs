using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OtakKvm.Core;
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
    UnexpectedPackageType,
    Cancelled,
}

/// <summary>
/// Implements the MWB handshake: 10 Handshake packets with random nonces,
/// then verify the server's HandshakeAck contains bit-inverted nonces.
/// See docs/PROTOCOL-LEGACY.md §10 and MWB <c>SocketStuff.cs:1089-1450</c>.
/// </summary>
public static class LegacyHandshake
{
    private const int HandshakeRepeats = 10;
    private const int PreTrustErrorLimit = PacketErrorCounter.MaxPreTrustErrors;

    /// <summary>
    /// Client-side handshake: generate nonces, send 10 Handshake packets,
    /// wait for a valid HandshakeAck with matching inverted nonces.
    /// </summary>
    public static async Task<HandshakeResult> PerformClientAsync(
        LegacyFrameReader reader,
        LegacyFrameWriter writer,
        MachineId selfId,
        string selfMachineName,
        CancellationToken ct = default)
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

        var packet = new LegacyDATA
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
        packet.WriteMachineName(selfMachineName);

        for (var i = 0; i < HandshakeRepeats; i++)
        {
            await writer.WriteAsync(packet, ct).ConfigureAwait(false);
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);

        uint expected1 = ~n1;
        uint expected2 = ~n2;
        uint expected3 = ~n3;
        uint expected4 = ~n4;

        return await WaitForAckAsync(
            reader, expected1, expected2, expected3, expected4, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Server-side handshake: read frames until a Handshake arrives, then
    /// respond with a HandshakeAck containing bit-inverted nonces.
    /// </summary>
    public static async Task<HandshakeResult> PerformServerAsync(
        LegacyFrameReader reader,
        LegacyFrameWriter writer,
        MachineId selfId,
        string selfMachineName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrEmpty(selfMachineName);

        var errors = 0;
        while (errors < PreTrustErrorLimit)
        {
            var frame = await reader.ReadAsync(ct).ConfigureAwait(false);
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

            if (frame.Packet.Type != LegacyPackageType.Handshake)
            {
                errors++;
                continue;
            }

            var remoteId = new MachineId(frame.Packet.Src);
            var remoteName = frame.Packet.ReadMachineName();

            var ack = new LegacyDATA
            {
                Type = LegacyPackageType.HandshakeAck,
                Id = 0,
                Src = selfId.Value,
                Des = 0,
                Machine1 = ~frame.Packet.Machine1,
                Machine2 = ~frame.Packet.Machine2,
                Machine3 = ~frame.Packet.Machine3,
                Machine4 = ~frame.Packet.Machine4,
            };
            ack.WriteMachineName(selfMachineName);

            await writer.WriteAsync(ack, ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);

            return new HandshakeResult(HandshakeOutcome.Ok, remoteId, remoteName, null);
        }

        return new HandshakeResult(HandshakeOutcome.TooManyInvalidPackets, default, null,
            $"server: received {errors} invalid frames before any Handshake");
    }

    private static async Task<HandshakeResult> WaitForAckAsync(
        LegacyFrameReader reader,
        uint expected1,
        uint expected2,
        uint expected3,
        uint expected4,
        CancellationToken ct)
    {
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

            if (frame.Packet.Type != LegacyPackageType.HandshakeAck)
            {
                // Non-ACK packets received during handshake — tolerate up to the pre-trust limit.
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

            return new HandshakeResult(
                HandshakeOutcome.Ok,
                new MachineId(frame.Packet.Src),
                frame.Packet.ReadMachineName(),
                null);
        }

        return new HandshakeResult(HandshakeOutcome.TooManyInvalidPackets, default, null,
            $"client: received {errors} invalid frames before HandshakeAck");
    }
}
