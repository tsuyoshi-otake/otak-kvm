#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The error code the connection status shows for a listener that did not
/// start (#14): the tray says "port in use" only for a real 10048.
/// </summary>
public class ListenerFailureTests
{
    [Fact]
    public async Task ALegacyListenerOnATakenPort_Is10048()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var port = ((IPEndPoint)holder.LocalEndpoint).Port;
        await using var server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", "1234567890ABCDEF", new SystemClock()),
            new IPEndPoint(IPAddress.Loopback, port));

        var ex = Should.Throw<Exception>(server.Start);

        ListenerFailure.ErrorCodeOf(ex).ShouldBe(10048);
    }

    [Fact]
    public async Task ANativeListenerOnATakenPort_Is10048()
    {
        if (!QuicListener.IsSupported)
        {
            Assert.Skip("QUIC is not available on this host.");
        }

        using var holder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)holder.Client.LocalEndPoint!).Port;
        using var cert = SelfSignedCertificate.Generate("CN=listener-failure-test");
        await using var server = new NativeQuicServer(
            cert, new MachineId(0xBBBB2222u), "HOST-B", new IPEndPoint(IPAddress.Loopback, port));

        var ex = await Should.ThrowAsync<Exception>(() => server.StartAsync(TestContext.Current.CancellationToken));

        ListenerFailure.ErrorCodeOf(ex).ShouldBe(10048);
    }

    [Fact]
    public void ASocketErrorDeeperInTheChain_KeepsItsCode()
    {
        var ex = new IOException("outer", new AggregateException(new SocketException((int)SocketError.AccessDenied)));

        ListenerFailure.ErrorCodeOf(ex).ShouldBe(10013);
    }

    [Fact]
    public void AQuicErrorWithoutASocketError_HasNoCode()
    {
        ListenerFailure.ErrorCodeOf(new QuicException(QuicError.InternalError, null, "internal")).ShouldBeNull();
    }

    [Fact]
    public void AFailureWithoutASocketError_HasNoCode()
    {
        ListenerFailure.ErrorCodeOf(new InvalidOperationException("no certificate")).ShouldBeNull();
    }
}
