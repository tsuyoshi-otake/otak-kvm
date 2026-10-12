using System.Net.Sockets;

namespace OtakKvm.Service;

/// <summary>
/// The Winsock error behind a listener that did not start, for the
/// connection status (#14): the tray tells "port in use" (10048) and
/// "access denied" (10013) apart from other failures.
/// </summary>
internal static class ListenerFailure
{
    /// <summary>
    /// The error code of the first <see cref="SocketException"/> in
    /// <paramref name="ex"/>'s chain; null when there is none. A QUIC
    /// listener whose port is taken throws one too (since .NET 8).
    /// </summary>
    public static int? ErrorCodeOf(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException socket)
            {
                return (int)socket.SocketErrorCode;
            }
        }

        return null;
    }
}
