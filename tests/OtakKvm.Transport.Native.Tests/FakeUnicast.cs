using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// A NIC address as Windows reports it: the prefix in
/// <see cref="PrefixLength"/>, the matching mask in <see cref="IPv4Mask"/>
/// for IPv4, and 0.0.0.0 in <see cref="IPv4Mask"/> for IPv6.
/// </summary>
internal sealed class FakeUnicast : UnicastIPAddressInformation
{
    public FakeUnicast(string address, int prefixLength)
    {
        Address = IPAddress.Parse(address);
        PrefixLength = prefixLength;
        IPv4Mask = Address.AddressFamily == AddressFamily.InterNetwork && prefixLength is >= 0 and <= 32
            ? new IPAddress(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(
                prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength)))
            : IPAddress.Any;
    }

    public override IPAddress Address { get; }
    public override IPAddress IPv4Mask { get; }
    public override int PrefixLength { get; }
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
