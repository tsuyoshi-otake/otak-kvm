using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

/// <summary>
/// Monitor rectangles, the park point, the Win32 layout and the screen
/// geometry line logged when capture starts (#37).
/// </summary>
public sealed class MonitorLayoutTests
{
    // An L: A (primary) is 1920x2160 at the origin, B is 1920x1080 to its
    // right. The center of their bounding box (1920,1080) is on no monitor.
    private static FixedMonitorLayout LLayout => new(
        new MonitorRect(0, 0, 1920, 2160),
        new MonitorRect(1920, 0, 3840, 1080));

    [Fact]
    public void Contains_TreatsRightAndBottomAsExclusive()
    {
        var monitor = new MonitorRect(1920, 0, 3840, 1080);

        monitor.Contains(1920, 0).ShouldBeTrue();
        monitor.Contains(3839, 1079).ShouldBeTrue();
        monitor.Contains(1919, 500).ShouldBeFalse();
        monitor.Contains(3840, 500).ShouldBeFalse();
        monitor.Contains(2000, -1).ShouldBeFalse();
        monitor.Contains(2000, 1080).ShouldBeFalse();
    }

    [Theory]
    [InlineData(-50, 500, 1930, 500)]     // past the left edge
    [InlineData(5000, -7, 3829, 210)]     // past the right and top edges
    [InlineData(2500, 9999, 2500, 1269)]  // past the bottom edge
    [InlineData(2500, 700, 2500, 700)]    // already inside
    public void ClampInside_KeepsThePointTheInsetInsideEachEdge(int x, int y, int expectedX, int expectedY)
    {
        var monitor = new MonitorRect(1920, 200, 3840, 1280);

        monitor.ClampInside(x, y, inset: 10).ShouldBe((expectedX, expectedY));
    }

    [Fact]
    public void ClampInside_UsesTheCenter_OnAnAxisTooShortForTheInset()
    {
        new MonitorRect(100, 0, 115, 1080).ClampInside(0, 0, inset: 10).ShouldBe((107, 10));
    }

    [Fact]
    public void ParkPoint_IsThePrimaryMonitorsCenter()
    {
        LLayout.ParkPoint().ShouldBe((960, 1080));
        new FixedMonitorLayout(new MonitorRect(100, 50, 300, 250)).ParkPoint().ShouldBe((200, 150));
    }

    [Fact]
    public void Engine_AnchorsAbsorbedMovesAtThePrimaryMonitorsCenter()
    {
        // The switcher parks the cursor at ParkPoint; the engine must measure
        // the absorbed moves from the same point or the remote cursor drifts.
        var ownership = new CursorOwnership(new MachineId(0x11111111u));
        using var engine = new InputEngine(monitors: LLayout);
        engine.AttachOwnership(ownership);

        ownership.SwitchTo(new MachineId(0x22222222u));

        engine.ParkAnchor.ShouldBe((960, 1080));
    }

    [Fact]
    public void Win32Layout_FindsThePrimaryMonitorAtTheOrigin()
    {
        // A wrong MONITORINFO layout makes GetMonitorInfo fail and every
        // answer fall back to the virtual desktop.
        var layout = Win32MonitorLayout.Instance;
        var primary = layout.Primary;

        (primary.Left, primary.Top).ShouldBe((0, 0));
        (primary.Width, primary.Height).ShouldBe((
            Interop.NativeMethods.GetSystemMetrics(Interop.NativeMethods.SM_CXSCREEN),
            Interop.NativeMethods.GetSystemMetrics(Interop.NativeMethods.SM_CYSCREEN)));
        layout.MonitorAt(primary.Width / 2, primary.Height / 2).ShouldBe(primary);
        layout.NearestTo(-1_000_000, -1_000_000).Width.ShouldBeGreaterThan(0);
        layout.MonitorAt(-1_000_000, -1_000_000).ShouldBeNull();
    }

    [Theory]
    [InlineData(-1, "Unaware")]
    [InlineData(-2, "System")]
    [InlineData(-3, "PerMonitor")]
    [InlineData(-4, "PerMonitorV2")]
    [InlineData(-5, "UnawareGdiScaled")]
    [InlineData(12345, "Invalid")]
    public void DescribeAwareness_NamesEachContext(long context, string expected)
    {
        ScreenGeometryReport.DescribeAwareness((IntPtr)context).ShouldBe(expected);
    }

    [Fact]
    public void Log_PerMonitorV2_IsInformationWithTheGeometry()
    {
        var log = new DiagnosticLogCapture<MonitorLayoutTests>();
        var layout = new FixedMonitorLayout(new MonitorRect(0, 0, 2560, 1440));

        ScreenGeometryReport.Log(log, layout, (IntPtr)(-4));

        var entry = log.WithId(KvmLogEvents.ScreenGeometry.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Message.ShouldStartWith("Screen geometry: DPI awareness PerMonitorV2, ");
        entry.Prop<string>("DpiAwareness").ShouldBe("PerMonitorV2");
        entry.Prop<int>("PrimaryWidth").ShouldBe(2560);
        entry.Prop<int>("PrimaryHeight").ShouldBe(1440);
        foreach (var name in new[] { "MonitorCount", "VirtualLeft", "VirtualTop", "VirtualWidth", "VirtualHeight" })
        {
            entry.Properties.ContainsKey(name).ShouldBeTrue(name);
        }
    }

    [Theory]
    [InlineData(-1, "Unaware")]
    [InlineData(-2, "System")]
    [InlineData(-3, "PerMonitor")]
    [InlineData(-5, "UnawareGdiScaled")]
    public void Log_AnyOtherAwareness_IsAWarning(long context, string awareness)
    {
        var log = new DiagnosticLogCapture<MonitorLayoutTests>();

        ScreenGeometryReport.Log(log, LLayout, (IntPtr)context);

        var entry = log.WithId(KvmLogEvents.ScreenGeometry.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("DpiAwareness").ShouldBe(awareness);
    }

    [Fact]
    public void Log_ForThisProcess_WritesOneLine()
    {
        var log = new DiagnosticLogCapture<MonitorLayoutTests>();

        ScreenGeometryReport.Log(log, LLayout);

        var entry = log.WithId(KvmLogEvents.ScreenGeometry.Id).ShouldHaveSingleItem();
        entry.Prop<string>("DpiAwareness").ShouldBeOneOf("Unaware", "System", "PerMonitor", "PerMonitorV2", "UnawareGdiScaled");
    }

    [Fact]
    public void Log_NeverThrows_WhenTheMonitorsCannotBeRead()
    {
        var log = new DiagnosticLogCapture<MonitorLayoutTests>();

        ScreenGeometryReport.Log(log, new ThrowingLayout(), (IntPtr)(-4));

        var entry = log.WithId(KvmLogEvents.ScreenGeometry.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Exception.ShouldBeOfType<InvalidOperationException>();
    }

    private sealed class ThrowingLayout : IMonitorLayout
    {
        public MonitorRect Primary => throw new InvalidOperationException("no display");

        public MonitorRect? MonitorAt(int x, int y) => throw new InvalidOperationException("no display");

        public MonitorRect NearestTo(int x, int y) => throw new InvalidOperationException("no display");
    }
}
