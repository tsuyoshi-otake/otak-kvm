using System.Net;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core.Tests;

public class EndpointTextTests
{
    [Fact]
    public void IPv4Endpoint_IsAddressColonPort()
    {
        EndpointText.Format(new IPEndPoint(IPAddress.Parse("10.0.0.2"), 51234)).ShouldBe("10.0.0.2:51234");
    }

    [Fact]
    public void IPv4MappedIPv6Endpoint_IsShownAsPlainIPv4()
    {
        var mapped = new IPEndPoint(IPAddress.Parse("10.0.0.2").MapToIPv6(), 51234);

        EndpointText.Format(mapped).ShouldBe("10.0.0.2:51234");
    }

    [Fact]
    public void RealIPv6Endpoint_KeepsItsBrackets()
    {
        EndpointText.Format(new IPEndPoint(IPAddress.Parse("fe80::1"), 15101)).ShouldBe("[fe80::1]:15101");
    }

    [Fact]
    public void NullEndpoint_IsNull()
    {
        EndpointText.Format(null).ShouldBeNull();
    }

    [Fact]
    public void NonIpEndpoint_FallsBackToItsOwnText()
    {
        EndpointText.Format(new DnsEndPoint("pc-b.local", 15101)).ShouldBe(new DnsEndPoint("pc-b.local", 15101).ToString());
    }
}
