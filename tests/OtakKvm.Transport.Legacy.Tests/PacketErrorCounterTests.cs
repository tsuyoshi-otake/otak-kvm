using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

public class PacketErrorCounterTests
{
    [Fact]
    public void Fresh_HasNoErrorsAndPreTrustThreshold()
    {
        var c = new PacketErrorCounter();
        c.Consecutive.ShouldBe(0);
        c.HandshakeCompleted.ShouldBeFalse();
        c.Threshold.ShouldBe(10);
    }

    [Fact]
    public void ValidPacket_ResetsCounter()
    {
        var c = new PacketErrorCounter();
        c.MarkInvalidPacket();
        c.MarkInvalidPacket();
        c.MarkValidPacket();
        c.Consecutive.ShouldBe(0);
    }

    [Fact]
    public void HandshakeCompleted_LowersThresholdToFive()
    {
        var c = new PacketErrorCounter();
        c.MarkHandshakeCompleted();
        c.Threshold.ShouldBe(5);
    }

    [Fact]
    public void InvalidPackets_BeforeHandshake_TriggerAtTen()
    {
        var c = new PacketErrorCounter();
        for (var i = 0; i < 9; i++)
        {
            c.MarkInvalidPacket().ShouldBeFalse();
        }

        c.MarkInvalidPacket().ShouldBeTrue();
    }

    [Fact]
    public void InvalidPackets_AfterHandshake_TriggerAtFive()
    {
        var c = new PacketErrorCounter();
        c.MarkHandshakeCompleted();
        for (var i = 0; i < 4; i++)
        {
            c.MarkInvalidPacket().ShouldBeFalse();
        }

        c.MarkInvalidPacket().ShouldBeTrue();
    }

    [Fact]
    public void Reset_ReturnsToInitialState()
    {
        var c = new PacketErrorCounter();
        c.MarkHandshakeCompleted();
        c.MarkInvalidPacket();
        c.MarkInvalidPacket();

        c.Reset();
        c.Consecutive.ShouldBe(0);
        c.HandshakeCompleted.ShouldBeFalse();
        c.Threshold.ShouldBe(10);
    }
}
