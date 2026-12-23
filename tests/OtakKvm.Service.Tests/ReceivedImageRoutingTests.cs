using OtakKvm.Core;
using OtakKvm.TestSupport;
using Shouldly;
using Xunit;

namespace OtakKvm.Service.Tests;

/// <summary>
/// An image that arrived on the clipboard port (15100) speaks for a machine
/// only while that machine has an MWB session.
/// </summary>
public sealed class ReceivedImageRoutingTests
{
    private static readonly MachineId Sender = new(2);

    private readonly List<InputEvent> _delivered = [];

    private PacketRouter Router(params IPeer[] peers)
    {
        var router = new PacketRouter { SelfId = new MachineId(1), DeliverLocal = (_, evt) => _delivered.Add(evt) };
        foreach (var peer in peers)
        {
            router.AddPeer(peer);
        }

        return router;
    }

    [Fact]
    public void ImageOfAConnectedMwbMachine_IsDeliveredHereAndForwarded_Once()
    {
        var sender = new DiagnosticStubPeer(Sender);
        var other = new DiagnosticStubPeer(new MachineId(3)) { Kind = PeerKind.Native };
        using var router = Router(sender, other);
        var image = PngSample.Event(Sender, PngSample.OfLength(5000));

        KvmWorker.TryRouteReceivedImage(router, image, CancellationToken.None).ShouldBeTrue();

        _delivered.ShouldHaveSingleItem().ShouldBeSameAs(image);
        other.Sent.ShouldHaveSingleItem().ShouldBeSameAs(image);
        sender.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(3, PeerKind.Legacy)]
    [InlineData(2, PeerKind.Native)]
    public void ImageOfAMachineWithoutAnMwbSession_IsRefused(int connected, PeerKind kind)
    {
        var peer = new DiagnosticStubPeer(new MachineId((uint)connected)) { Kind = kind };
        using var router = Router(peer);

        KvmWorker.TryRouteReceivedImage(router, PngSample.Event(Sender, PngSample.OfLength(5000)), CancellationToken.None)
            .ShouldBeFalse();

        _delivered.ShouldBeEmpty();
        peer.Sent.ShouldBeEmpty();
    }
}
