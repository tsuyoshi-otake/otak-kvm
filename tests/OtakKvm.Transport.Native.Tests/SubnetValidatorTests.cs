using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using OtakKvm.Transport.Native.Validation;

namespace OtakKvm.Transport.Native.Tests;

public sealed class SubnetValidatorTests
{
    [Fact]
    public void DifferentAddressFamilies_NeverMatch()
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse("2001:db8::1"),
            [new FakeUnicast("192.168.1.10", 24)]).ShouldBeFalse();
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse("192.168.1.42"),
            [new FakeUnicast("2001:db8::10", 64)]).ShouldBeFalse();
    }

    [Fact]
    public void SameSubnet_Matches()
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse("192.168.1.42"),
            [new FakeUnicast("192.168.1.10", 24)]).ShouldBeTrue();
    }

    [Fact]
    public void DifferentSubnet_Rejected()
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse("192.168.2.1"),
            [new FakeUnicast("192.168.1.10", 24)]).ShouldBeFalse();
    }

    [Fact]
    public void MultipleInterfaces_AnyMatchSucceeds()
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse("10.1.2.3"),
            [new FakeUnicast("192.168.1.10", 24), new FakeUnicast("10.0.0.5", 8)]).ShouldBeTrue();
    }

    [Theory]
    [InlineData("10.1.16.1", true)]
    [InlineData("10.1.31.255", true)]
    [InlineData("10.1.32.1", false)]
    [InlineData("10.1.15.255", false)]
    public void PrefixEndingInsideAByte_ComparesItsLeadingBits(string remote, bool expected)
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse(remote),
            [new FakeUnicast("10.1.20.5", 20)]).ShouldBe(expected);
    }

    // A dual-mode socket (the MWB TCP listeners) reports an IPv4 peer as
    // ::ffff:a.b.c.d.
    [Theory]
    [InlineData("::ffff:192.168.1.42", true)]
    [InlineData("::ffff:192.168.2.1", false)]
    public void Ipv4MappedRemote_IsComparedAsIpv4(string remote, bool expected)
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse(remote),
            [new FakeUnicast("192.168.1.10", 24), new FakeUnicast("2001:db8:1:2::10", 64)]).ShouldBe(expected);
    }

    // Windows reports IPv4Mask 0.0.0.0 for an IPv6 address; only
    // PrefixLength carries its prefix.
    [Theory]
    [InlineData("2001:db8:1:2::99", true)]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", true)]
    [InlineData("2001:db8:1:3::1", false)]
    [InlineData("2001:db8:2:2::99", false)]
    public void Ipv6Remote_IsComparedOverThePrefixLength(string remote, bool expected)
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse(remote),
            [new FakeUnicast("192.168.1.10", 24), new FakeUnicast("2001:db8:1:2::10", 64)]).ShouldBe(expected);
    }

    // fe80::/64 is the same on every link; the scope id names the
    // interface the peer reached us on (Windows sets it on accept).
    [Theory]
    [InlineData("fe80::99%25", true)]
    [InlineData("fe80::99%2", true)]
    [InlineData("fe80::99%7", false)]
    public void LinkLocalRemote_MatchesOnlyTheInterfaceItArrivedOn(string remote, bool expected)
    {
        UnicastIPAddressInformation[] locals =
        [
            new FakeUnicast("fe80::1%25", 64),
            new FakeUnicast("fe80::2%2", 64),
            new FakeUnicast("192.168.1.10", 24),
        ];

        SubnetValidator.IsSameSubnet(IPAddress.Parse(remote), locals).ShouldBe(expected);
    }

    [Fact]
    public void LinkLocalRemote_WithoutAScopeId_IsRejected()
    {
        UnicastIPAddressInformation[] locals =
        [
            new FakeUnicast("fe80::1", 64),
            new FakeUnicast("fe80::2%25", 64),
        ];

        SubnetValidator.IsSameSubnet(IPAddress.Parse("fe80::99"), locals).ShouldBeFalse();
    }

    // A /0 would make every address "same subnet"; a prefix longer than
    // the address is not a subnet at all.
    [Theory]
    [InlineData("192.168.1.10", 0, "203.0.113.7")]
    [InlineData("192.168.1.10", 33, "192.168.1.10")]
    [InlineData("2001:db8::1", 0, "2001:db8:ffff::1")]
    [InlineData("2001:db8::1", 129, "2001:db8::1")]
    public void PrefixLengthOutsideTheAddressSize_NeverMatches(string local, int prefixLength, string remote)
    {
        SubnetValidator.IsSameSubnet(
            IPAddress.Parse(remote),
            [new FakeUnicast(local, prefixLength)]).ShouldBeFalse();
    }

    // The real NIC entries of this host, through the cached overload the
    // listeners use: each address must be in its own subnet.
    [Fact]
    public void EveryAddressOfThisMachine_IsInItsOwnSubnet()
    {
        var addresses = ActiveNonLoopbackAddresses();

        foreach (var address in addresses)
        {
            var what = $"{address.AddressFamily} address (link-local: {address.IsIPv6LinkLocal})";
            SubnetValidator.IsSameSubnet(address).ShouldBeTrue(what);
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                SubnetValidator.IsSameSubnet(address.MapToIPv6()).ShouldBeTrue("IPv4-mapped " + what);
            }
        }
    }

    // The loopback interface is not a subnet a peer can share; only a host
    // with no active interface at all lets every address through.
    [Fact]
    public void Loopback_IsRejected_WhileThisHostHasAnActiveInterface()
    {
        ActiveNonLoopbackAddresses();

        SubnetValidator.IsSameSubnet(IPAddress.Loopback).ShouldBeFalse();
        SubnetValidator.IsSameSubnet(IPAddress.IPv6Loopback).ShouldBeFalse();
    }

    private static IPAddress[] ActiveNonLoopbackAddresses()
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Select(ua => ua.Address)
            .Where(address => !IPAddress.IsLoopback(address))
            .ToArray();
        if (addresses.Length == 0)
        {
            Assert.Skip("This host has no active non-loopback interface.");
        }

        return addresses;
    }
}
