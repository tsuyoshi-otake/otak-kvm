using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// What a power-mode change does to the reconnectors: a resume wakes them,
/// since the peers they lost while asleep may answer again; a suspend is
/// only logged (<see cref="KvmLogEvents.PowerModeChanged"/>), so a
/// disconnect can be matched to the sleep that caused it.
/// </summary>
internal static class PowerModeWake
{
    /// <param name="mode">The mode <c>SystemEvents.PowerModeChanged</c> reported.</param>
    /// <param name="logger">Receives <see cref="KvmLogEvents.PowerModeChanged"/>.</param>
    /// <param name="wake">Wakes the reconnectors; returns how many it notified.</param>
    /// <returns>How many reconnectors were notified.</returns>
    public static int Handle(PowerModes mode, ILogger logger, Func<int> wake)
    {
        var notified = mode == PowerModes.Resume ? wake() : 0;

        // StatusChange is a battery or AC change, frequent on a laptop and
        // unrelated to connectivity.
        logger.Log(
            mode == PowerModes.StatusChange ? LogLevel.Debug : LogLevel.Information,
            KvmLogEvents.PowerModeChanged,
            "Power mode {Mode}; woke {Notified} reconnector(s)",
            mode.ToString(),
            notified);
        return notified;
    }
}
