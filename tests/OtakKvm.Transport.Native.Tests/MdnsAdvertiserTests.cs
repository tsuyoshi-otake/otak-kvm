using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Discovery;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #30: mDNS failing to start costs only discovery; it must not take the
/// service down or leave anything half started.
/// </summary>
public sealed class MdnsAdvertiserTests
{
    [Fact]
    public void Start_WhenMulticastCannotStart_ReturnsFalse_LogsAnError_AndDisposeIsSafe()
    {
        var log = new DiagnosticLogCapture();
        var advertiser = new MdnsAdvertiser(
            log, () => throw new InvalidOperationException("No usable network interface (test)."));

        advertiser.Start(new MachineId(0x1234u), "HOST", 15201).ShouldBeFalse();

        var entry = log.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Exception.ShouldBeOfType<InvalidOperationException>();
        Should.NotThrow(advertiser.Dispose);
        Should.NotThrow(advertiser.Dispose);
    }

    [Fact]
    public void Dispose_BeforeStart_IsSafe()
    {
        var advertiser = new MdnsAdvertiser();

        Should.NotThrow(advertiser.Dispose);
    }
}
