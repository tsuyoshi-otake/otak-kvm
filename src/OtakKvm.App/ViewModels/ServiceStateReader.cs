using System.IO;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Reads the Service state for the tray's 5 s poll (#16). It asks on the push
/// connection the tray already keeps open, so a poll no longer opens and closes
/// a pipe connection of its own: that wrote an IPC connect and disconnect line
/// every 5 s, about a third of the diagnostics log. Without a push connection,
/// or when that one has just closed, it falls back to a short-lived connection
/// as before.
/// </summary>
internal static class ServiceStateReader
{
    /// <param name="shared">The tray's push connection, or null while it has none.</param>
    /// <param name="connect">Opens a short-lived connection; disposed after the call.</param>
    /// <exception cref="ServiceUnavailableException">No pipe accepted a connection.</exception>
    /// <exception cref="TimeoutException">
    /// The Service accepted but did not answer in time. Not retried on a fresh
    /// connection: a hung Service would only hold the poll up twice as long,
    /// and the push loop's own ping drops the stuck connection.
    /// </exception>
    public static async Task<ServiceStatusSnapshot> ReadAsync(
        OtakKvmServiceClient? shared, Func<Task<OtakKvmServiceClient>> connect)
    {
        ArgumentNullException.ThrowIfNull(connect);
        if (shared is not null)
        {
            try
            {
                return await shared.GetStateAsync();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The push connection closed under the call (the Service
                // restarted, or the push loop is replacing it): ask anew.
            }
        }

        await using var client = await connect();
        return await client.GetStateAsync();
    }
}
