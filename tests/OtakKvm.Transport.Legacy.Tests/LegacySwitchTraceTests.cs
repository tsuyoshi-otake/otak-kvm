using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The record of what a legacy session wrote and read right after a switch
/// to that peer (#6): what it lists, what it only counts, and when a trace
/// ends.
/// </summary>
public class LegacySwitchTraceTests
{
    private static readonly MachineId Peer = new(0xBBBB2222u);
    private static readonly MachineId Self = new(0xAAAA1111u);
    private static readonly TimeSpan T0 = TimeSpan.FromSeconds(10);

    private static TimeSpan At(int ms) => T0 + TimeSpan.FromMilliseconds(ms);

    private static LegacyDATA Mouse(int flags, uint des) => new()
    {
        Type = LegacyPackageType.Mouse,
        Des = des,
        Md = new MouseData { X = 12345, Y = 54321, WheelDelta = 120, DwFlags = flags },
    };

    private static LegacyDATA Packet(LegacyPackageType type, uint des) => new() { Type = type, Des = des };

    [Fact]
    public void WithoutASwitch_NothingIsRecorded()
    {
        var trace = new LegacySwitchTrace();

        trace.RecordSent(At(1), Mouse(0x0200, Peer.Value), Peer);
        trace.RecordReceived(At(2), Packet(LegacyPackageType.Heartbeat, Self.Value), Self);
        trace.RecordInvalid(At(3), FrameReadOutcome.InvalidMagic);

        trace.Expire(1, At(4)).ShouldBeNull();
        trace.End("Reset", At(5)).ShouldBeNull();
    }

    [Fact]
    public void Packets_AreListedInOrder_WithOffsetSizeAndDestination()
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0).ShouldNotBeNull();

        trace.RecordSent(At(12), Mouse(0x0200, Peer.Value), Peer);
        trace.RecordReceived(At(20), Packet(LegacyPackageType.Heartbeat, Self.Value), Self);
        trace.RecordSent(At(30), Packet(LegacyPackageType.Keyboard, 255), Peer);
        trace.RecordSent(At(40), Mouse(0x0201, 0), Peer);
        trace.RecordSent(At(50), Mouse(0x0200, 0x12345678u), Peer);
        trace.RecordReceived(At(51), Packet(LegacyPackageType.Mouse, Peer.Value), Self);
        var summary = trace.End("Reset", At(52)).ShouldNotBeNull();

        summary.Outcome.ShouldBe("Reset");
        summary.WindowEnded.ShouldBeFalse();
        summary.ElapsedMs.ShouldBe(52);
        summary.Switches.ShouldBe(1);
        summary.SentPackets.ShouldBe(4);
        summary.SentBytes.ShouldBe(4 * 32);
        summary.ReceivedPackets.ShouldBe(2);
        summary.ReceivedBytes.ShouldBe(64 + 32);
        summary.Packets.ShouldBe(
            "+12ms Out Mouse:Move 32B Peer, +20ms In Heartbeat 64B Self, +30ms Out Keyboard 32B All, "
            + "+40ms Out Mouse:LeftDown 32B None, +50ms Out Mouse:Move 32B Other, +51ms In Mouse:Other 32B Other");
        summary.Counts.ShouldBe("In Heartbeat=1, In Mouse:Other=1, Out Keyboard=1, Out Mouse:LeftDown=1, Out Mouse:Move=2");
    }

    [Theory]
    [InlineData(0x0200, "Move")]
    [InlineData(0x0201, "LeftDown")]
    [InlineData(0x0202, "LeftUp")]
    [InlineData(0x0204, "RightDown")]
    [InlineData(0x0205, "RightUp")]
    [InlineData(0x0207, "MiddleDown")]
    [InlineData(0x0208, "MiddleUp")]
    [InlineData(0x020A, "Wheel")]
    [InlineData(0x020B, "XDown")]
    [InlineData(0x020C, "XUp")]
    [InlineData(0x020E, "HWheel")]
    [InlineData(0x0203, "Other")]
    public void MouseKind_ComesFromTheMessage_NeverTheCoordinates(int flags, string kind)
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0);

        trace.RecordSent(At(1), Mouse(flags, Peer.Value), Peer);
        var summary = trace.End("Reset", At(2)).ShouldNotBeNull();

        summary.Packets.ShouldBe($"+1ms Out Mouse:{kind} 32B Peer");
        summary.Packets.ShouldNotContain("12345");
        summary.Packets.ShouldNotContain("54321");
        summary.Packets.ShouldNotContain("120");
    }

    [Fact]
    public void InvalidFrames_AreListedAsReceived_WithoutASize()
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0);

        trace.RecordInvalid(At(5), FrameReadOutcome.InvalidMagic);
        trace.RecordInvalid(At(6), FrameReadOutcome.InvalidChecksum);
        var summary = trace.End("InvalidPacketThreshold", At(7)).ShouldNotBeNull();

        summary.Packets.ShouldBe("+5ms In InvalidMagic, +6ms In InvalidChecksum");
        summary.ReceivedPackets.ShouldBe(2);
        summary.ReceivedBytes.ShouldBe(0);
        summary.SentPackets.ShouldBe(0);
        summary.Counts.ShouldBe("In InvalidChecksum=1, In InvalidMagic=1");
    }

    [Fact]
    public void AfterMaxListed_PacketsAreOnlyCounted()
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0);

        for (var i = 0; i < LegacySwitchTrace.MaxListed + 4; i++)
        {
            trace.RecordSent(At(i), Mouse(0x0200, Peer.Value), Peer);
        }

        var summary = trace.End("Reset", At(100)).ShouldNotBeNull();

        summary.SentPackets.ShouldBe(LegacySwitchTrace.MaxListed + 4);
        summary.SentBytes.ShouldBe((LegacySwitchTrace.MaxListed + 4) * 32);
        summary.Packets.Split(", +").Length.ShouldBe(LegacySwitchTrace.MaxListed);
        summary.Packets.ShouldStartWith("+0ms Out Mouse:Move 32B Peer, +1ms ");
        summary.Packets.ShouldEndWith("+15ms Out Mouse:Move 32B Peer, and 4 more");
        summary.Counts.ShouldBe("Out Mouse:Move=20");
    }

    [Fact]
    public void ExactlyMaxListed_SaysNothingMore()
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0);

        for (var i = 0; i < LegacySwitchTrace.MaxListed; i++)
        {
            trace.RecordSent(At(i), Mouse(0x0200, Peer.Value), Peer);
        }

        var summary = trace.End("Reset", At(100)).ShouldNotBeNull();

        summary.Packets.ShouldEndWith("+15ms Out Mouse:Move 32B Peer");
        summary.Packets.ShouldNotContain("more");
    }

    [Fact]
    public void OnlyPacketsInsideTheWindow_AreRecorded()
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0);

        trace.RecordSent(At(-1), Mouse(0x0200, Peer.Value), Peer);
        trace.RecordSent(At(0), Mouse(0x0201, Peer.Value), Peer);
        trace.RecordSent(At(999), Mouse(0x0202, Peer.Value), Peer);
        trace.RecordSent(At(1000), Mouse(0x0204, Peer.Value), Peer);
        var summary = trace.End("Reset", At(1001)).ShouldNotBeNull();

        summary.Packets.ShouldBe("+0ms Out Mouse:LeftDown 32B Peer, +999ms Out Mouse:LeftUp 32B Peer");
        summary.SentPackets.ShouldBe(2);
    }

    [Fact]
    public void NoPackets_IsSaidPlainly()
    {
        var trace = new LegacySwitchTrace();
        trace.Start(T0);

        var summary = trace.End("StreamEnded", At(3)).ShouldNotBeNull();

        summary.Packets.ShouldBe("none");
        summary.Counts.ShouldBe("none");
        summary.SentPackets.ShouldBe(0);
        summary.ReceivedPackets.ShouldBe(0);
    }

    [Fact]
    public void Expire_EndsOnlyItsOwnTrace_WithWindowEnded()
    {
        var trace = new LegacySwitchTrace();
        var first = trace.Start(T0).ShouldNotBeNull();
        trace.RecordSent(At(1), Mouse(0x0200, Peer.Value), Peer);

        trace.Expire(first + 1, At(1000)).ShouldBeNull();
        var summary = trace.Expire(first, At(1003)).ShouldNotBeNull();
        summary.Outcome.ShouldBe(LegacySwitchTrace.WindowEnded);
        summary.WindowEnded.ShouldBeTrue();
        summary.ElapsedMs.ShouldBe(1003);
        summary.SentPackets.ShouldBe(1);
        trace.Expire(first, At(1004)).ShouldBeNull();

        // A new trace starts empty, and the old timer does not end it.
        var second = trace.Start(At(2000)).ShouldNotBeNull();
        second.ShouldNotBe(first);
        trace.Expire(first, At(2500)).ShouldBeNull();
        trace.RecordSent(At(2007), Mouse(0x0201, Peer.Value), Peer);
        var next = trace.End("Reset", At(2010)).ShouldNotBeNull();
        next.Packets.ShouldBe("+7ms Out Mouse:LeftDown 32B Peer");
        next.Counts.ShouldBe("Out Mouse:LeftDown=1");
        next.ElapsedMs.ShouldBe(10);
        next.Switches.ShouldBe(1);
    }

    [Fact]
    public void SwitchDuringATrace_IsCounted_AndKeepsItsWindow()
    {
        var trace = new LegacySwitchTrace();
        var generation = trace.Start(T0).ShouldNotBeNull();

        trace.Start(At(100)).ShouldBeNull();
        trace.Start(At(200)).ShouldBeNull();
        trace.RecordSent(At(1000), Mouse(0x0200, Peer.Value), Peer);
        var summary = trace.Expire(generation, At(1000)).ShouldNotBeNull();

        summary.Switches.ShouldBe(3);
        summary.SentPackets.ShouldBe(0);
    }

    [Fact]
    public void AfterTheSessionEnded_NoTraceStarts()
    {
        var trace = new LegacySwitchTrace();
        trace.End("Reset", At(0)).ShouldBeNull();

        trace.Start(At(1)).ShouldBeNull();
        trace.RecordSent(At(2), Mouse(0x0200, Peer.Value), Peer);
        trace.Expire(1, At(3)).ShouldBeNull();
        trace.End("Disposed", At(4)).ShouldBeNull();
    }

    [Fact]
    public void EndingTheSession_EndsTheRunningTrace_Once()
    {
        var trace = new LegacySwitchTrace();
        var generation = trace.Start(T0).ShouldNotBeNull();

        trace.End("Reset", At(40)).ShouldNotBeNull().Outcome.ShouldBe("Reset");

        trace.Expire(generation, At(1000)).ShouldBeNull();
        trace.End("Disposed", At(1100)).ShouldBeNull();
        trace.Start(At(1200)).ShouldBeNull();
    }
}
