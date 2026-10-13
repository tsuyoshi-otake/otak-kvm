#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net.Quic;

namespace OtakKvm.Transport.Native.Tests;

internal static class QuicTestSupport
{
    /// <summary>
    /// Skips the calling test on a host without QUIC (msquic), so it is
    /// reported as skipped instead of passing without checking anything.
    /// </summary>
    public static void SkipUnlessQuicIsAvailable() =>
        Assert.SkipUnless(
            QuicListener.IsSupported && QuicConnection.IsSupported,
            "QUIC (msquic) is not available on this host.");
}
