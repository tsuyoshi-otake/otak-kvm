using System.Net;
using System.Net.NetworkInformation;
using OtakKvm.Transport.Native.Validation;

namespace OtakKvm.Transport.Native.Tests;

public sealed class LocalAddressSnapshotTests
{
    private int _enumerations;

    private UnicastIPAddressInformation[] Enumerate(params UnicastIPAddressInformation[] result)
    {
        _enumerations++;
        return result;
    }

    [Fact]
    public void Get_EnumeratesOnce_ThenReturnsTheSameList()
    {
        var snapshot = new LocalAddressSnapshot(() => Enumerate(new FakeUnicast("192.168.1.10", 24)));

        var first = snapshot.Get();
        var second = snapshot.Get();

        second.ShouldBeSameAs(first);
        _enumerations.ShouldBe(1);
    }

    [Fact]
    public void Invalidate_MakesTheNextGetEnumerateAgain()
    {
        var snapshot = new LocalAddressSnapshot(() => Enumerate(new FakeUnicast("192.168.1.10", 24)));
        var before = snapshot.Get();

        snapshot.Invalidate();
        var after = snapshot.Get();

        after.ShouldNotBeSameAs(before);
        _enumerations.ShouldBe(2);
        snapshot.Get().ShouldBeSameAs(after);
        _enumerations.ShouldBe(2);
    }

    // A network change reported while the NICs are being read may be
    // missing from that list: it serves the call that read it, and the
    // next call reads the NICs again.
    [Fact]
    public void ListReadWhileTheNetworkChanged_IsUsedOnceButNotKept()
    {
        LocalAddressSnapshot? snapshot = null;
        snapshot = new LocalAddressSnapshot(() =>
        {
            if (_enumerations == 0)
            {
                snapshot!.Invalidate();
            }

            return Enumerate(new FakeUnicast("192.168.1.10", 24));
        });

        var duringChange = snapshot.Get();
        var next = snapshot.Get();

        next.ShouldNotBeSameAs(duringChange);
        _enumerations.ShouldBe(2);
        snapshot.Get().ShouldBeSameAs(next);
        _enumerations.ShouldBe(2);
    }

    [Fact]
    public void NoActiveInterface_AllowsEveryPeer_OtherwiseTheSubnetDecides()
    {
        var none = new LocalAddressSnapshot(() => Enumerate());
        SubnetValidator.IsSameSubnet(IPAddress.Parse("203.0.113.7"), none).ShouldBeTrue();

        var one = new LocalAddressSnapshot(() => Enumerate(new FakeUnicast("192.168.1.10", 24)));
        SubnetValidator.IsSameSubnet(IPAddress.Parse("203.0.113.7"), one).ShouldBeFalse();
        SubnetValidator.IsSameSubnet(IPAddress.Parse("192.168.1.20"), one).ShouldBeTrue();
    }
}
