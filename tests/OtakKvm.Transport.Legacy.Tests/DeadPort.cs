using System.Net;
using System.Net.Sockets;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// A loopback port that refuses connections for as long as this is alive:
/// the socket is bound but never listens. Binding and closing a listener to
/// find a free port instead lets a parallel test's socket take the port
/// before it is dialled, and the dial then succeeds.
/// </summary>
internal sealed class DeadPort : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    {
        ExclusiveAddressUse = true,
    };

    public DeadPort()
    {
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
    }

    public int Port { get; }

    public void Dispose() => _socket.Dispose();
}
