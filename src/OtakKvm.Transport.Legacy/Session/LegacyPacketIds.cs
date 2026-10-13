using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// The <see cref="Protocol.LegacyDATA.Id"/> of every packet this process
/// writes on an MWB control connection after the handshake, like MWB's
/// <c>Package.PackageID</c>: one counter for the whole process, never 0.
/// </summary>
/// <remarks>
/// MWB's <c>Receiver.PreProcess</c> drops a packet whose Id is among the
/// last 50 it processed from any connection, and that list starts as zeros
/// (#46). Ids that are 0, or that start again at 1 with each session, are
/// therefore dropped as repeats: the Hello that tells MWB this host's name
/// among them. The counter starts at a random value so a restarted process
/// does not repeat the Ids of the one before. Handshake packets keep Id 0;
/// MWB does not check them.
/// </remarks>
internal static class LegacyPacketIds
{
    private static int s_last = RandomNumberGenerator.GetInt32(1, int.MaxValue / 2);

    /// <summary>The next Id; safe to call from any thread.</summary>
    public static int Next()
    {
        int id;
        do
        {
            id = Interlocked.Increment(ref s_last);
        }
        while (id == 0);

        return id;
    }
}
