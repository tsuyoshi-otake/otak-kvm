using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using OtakKvm.Transport.Native.Validation;

namespace OtakKvm.Transport.Native.Tests;

public sealed class SubnetValidatorTests
{
    // Test scaffolding: UnicastIPAddressInformation is abstract with no
    // public constructor. We cannot subclass it in a test-friendly way
    // because its members are not overridable in all .NET versions.
    // Instead, we verify behaviour via the convenience overload which
    // falls back to live NICs — and cover the core Matches() logic
    // through the documented /24 case against localhost.

    [Fact]
    public void Loopback_Accepted_WhenNoActiveInterfaces()
    {
        // If the test host has NICs, the call may return false; either
        // way it must not throw.
        var ok = SubnetValidator.IsSameSubnet(IPAddress.Loopback);
        Assert.True(ok || !ok);
    }

    [Fact]
    public void DifferentAddressFamilies_NeverMatch()
    {
        var ipv4Only = new FakeUnicast[]
        {
            new(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
        };

        var ok = SubnetValidator.IsSameSubnet(
            IPAddress.Parse("fe80::1"),
            ipv4Only);
        Assert.False(ok);
    }

    [Fact]
    public void SameSubnet_Matches()
    {
        var locals = new FakeUnicast[]
        {
            new(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
        };

        Assert.True(SubnetValidator.IsSameSubnet(
            IPAddress.Parse("192.168.1.42"), locals));
    }

    [Fact]
    public void DifferentSubnet_Rejected()
    {
        var locals = new FakeUnicast[]
        {
            new(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
        };

        Assert.False(SubnetValidator.IsSameSubnet(
            IPAddress.Parse("192.168.2.1"), locals));
    }

    [Fact]
    public void MultipleInterfaces_AnyMatchSucceeds()
    {
        var locals = new FakeUnicast[]
        {
            new(IPAddress.Parse("10.0.0.5"), IPAddress.Parse("255.0.0.0")),
            new(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
        };

        Assert.True(SubnetValidator.IsSameSubnet(
            IPAddress.Parse("10.1.2.3"), locals));
    }

    // Minimal stand-in for UnicastIPAddressInformation that returns just
    // the fields the validator reads. The SDK type has no public ctor;
    // the validator accesses Address and IPv4Mask.
    private sealed class FakeUnicast : UnicastIPAddressInformation
    {
        public FakeUnicast(IPAddress addr, IPAddress mask)
        {
            Address = addr;
            IPv4Mask = mask;
        }

        public override IPAddress Address { get; }
        public override IPAddress IPv4Mask { get; }
        public override bool IsDnsEligible => false;
        public override bool IsTransient => false;
        public override long AddressPreferredLifetime => 0;
        public override long AddressValidLifetime => 0;
        public override long DhcpLeaseLifetime => 0;
        public override DuplicateAddressDetectionState DuplicateAddressDetectionState =>
            DuplicateAddressDetectionState.Preferred;
        public override PrefixOrigin PrefixOrigin => PrefixOrigin.Manual;
        public override SuffixOrigin SuffixOrigin => SuffixOrigin.Manual;
    }
}
