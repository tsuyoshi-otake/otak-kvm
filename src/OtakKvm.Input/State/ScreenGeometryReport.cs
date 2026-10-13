using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.State;

/// <summary>
/// Logs, once when input capture starts, which coordinate space the agent
/// works in (<see cref="KvmLogEvents.ScreenGeometry"/>, #37). The hook
/// reports per-monitor-aware (physical) points; in a process that is not
/// PerMonitorV2 aware, <c>GetSystemMetrics</c> and <c>SetCursorPos</c> are
/// scaled instead, so at display scaling other than 100% the edges and the
/// parked cursor would not match the hook's points.
/// </summary>
internal static class ScreenGeometryReport
{
    /// <summary>Log for this process's DPI awareness. Never throws.</summary>
    public static void Log(ILogger logger, IMonitorLayout monitors)
    {
        IntPtr context;
        try
        {
            context = NativeMethods.GetDpiAwarenessContextForProcess(IntPtr.Zero);
        }
        catch (Exception ex)
        {
            logger.LogWarning(KvmLogEvents.ScreenGeometry, ex, "Screen geometry could not be read");
            return;
        }

        Log(logger, monitors, context);
    }

    /// <summary>Log for the given DPI awareness context (tests pass the pseudo-handles). Never throws.</summary>
    internal static void Log(ILogger logger, IMonitorLayout monitors, IntPtr awarenessContext)
    {
        try
        {
            var awareness = DescribeAwareness(awarenessContext);
            var screen = ScreenConfiguration.Snapshot();
            var primary = monitors.Primary;
            logger.Log(
                awareness == "PerMonitorV2" ? LogLevel.Information : LogLevel.Warning,
                KvmLogEvents.ScreenGeometry,
                "Screen geometry: DPI awareness {DpiAwareness}, {MonitorCount} monitor(s), virtual desktop {VirtualLeft},{VirtualTop} {VirtualWidth}x{VirtualHeight}, primary {PrimaryWidth}x{PrimaryHeight}",
                awareness,
                NativeMethods.GetSystemMetrics(NativeMethods.SM_CMONITORS),
                screen.VirtualLeft,
                screen.VirtualTop,
                screen.VirtualWidth,
                screen.VirtualHeight,
                primary.Width,
                primary.Height);
        }
        catch (Exception ex)
        {
            logger.LogWarning(KvmLogEvents.ScreenGeometry, ex, "Screen geometry could not be read");
        }
    }

    /// <summary>
    /// PerMonitorV2, PerMonitor, System, UnawareGdiScaled, Unaware or Invalid.
    /// </summary>
    internal static string DescribeAwareness(IntPtr context)
    {
        if (NativeMethods.AreDpiAwarenessContextsEqual(context, NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
        {
            return "PerMonitorV2";
        }

        if (NativeMethods.AreDpiAwarenessContextsEqual(context, NativeMethods.DPI_AWARENESS_CONTEXT_UNAWARE_GDISCALED))
        {
            return "UnawareGdiScaled";
        }

        return NativeMethods.GetAwarenessFromDpiAwarenessContext(context) switch
        {
            0 => "Unaware",
            1 => "System",
            2 => "PerMonitor",
            _ => "Invalid",
        };
    }
}
