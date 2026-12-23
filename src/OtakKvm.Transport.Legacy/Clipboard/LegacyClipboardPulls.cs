using OtakKvm.Core;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Decides when a clipboard announcement (<c>Clipboard</c>, 69) is answered
/// with a pull. MWB writes each announcement to both of its connections to a
/// machine, so one instance is shared by every session of the Service: one
/// pull per announcement, one at a time per machine, and only the newest
/// announcement waits.
/// </summary>
/// <remarks>Thread-safe. A pull reports its own failures; what it still throws is ignored.</remarks>
public sealed class LegacyClipboardPulls
{
    private readonly Lock _gate = new();
    private readonly Dictionary<MachineId, Machine> _machines = [];

    private sealed class Machine
    {
        public int? LastAnnouncement { get; set; }

        /// <summary>Cancels the pull in progress; null when none is.</summary>
        public CancellationTokenSource? Running { get; set; }

        public Func<CancellationToken, Task>? Waiting { get; set; }
    }

    /// <summary>
    /// <paramref name="machine"/> announced new clipboard content in packet
    /// <paramref name="announcement"/>. Runs <paramref name="pull"/> in the
    /// background, after cancelling a pull of that machine still in progress,
    /// unless this announcement was already seen.
    /// </summary>
    public void Announced(MachineId machine, int announcement, Func<CancellationToken, Task> pull)
    {
        ArgumentNullException.ThrowIfNull(pull);
        lock (_gate)
        {
            if (!_machines.TryGetValue(machine, out var entry))
            {
                _machines[machine] = entry = new Machine();
            }

            if (entry.LastAnnouncement == announcement)
            {
                return;
            }

            entry.LastAnnouncement = announcement;
            if (entry.Running is { } running)
            {
                entry.Waiting = pull;
                _ = running.CancelAsync();
                return;
            }

            entry.Running = new CancellationTokenSource();
            var superseded = entry.Running.Token;
            _ = Task.Run(() => RunAsync(entry, pull, superseded));
        }
    }

    /// <summary>
    /// Clipboard content of <paramref name="machine"/> arrived in another way,
    /// so what a pull in progress would bring is older than it.
    /// </summary>
    public void ContentArrived(MachineId machine)
    {
        lock (_gate)
        {
            if (_machines.TryGetValue(machine, out var entry) && entry.Running is { } running)
            {
                entry.Waiting = null;
                _ = running.CancelAsync();
            }
        }
    }

    // Async, so that a pull that throws before its first await fails its task too.
    private static async Task StartAsync(Func<CancellationToken, Task> pull, CancellationToken superseded) =>
        await pull(superseded).ConfigureAwait(false);

    private async Task RunAsync(Machine entry, Func<CancellationToken, Task> pull, CancellationToken superseded)
    {
        while (true)
        {
            await StartAsync(pull, superseded).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (_gate)
            {
                // The old source is not disposed: without a timer or a wait
                // handle there is nothing to release, and a CancelAsync may
                // still be running.
                entry.Running = null;
                if (entry.Waiting is not { } next)
                {
                    return;
                }

                entry.Waiting = null;
                entry.Running = new CancellationTokenSource();
                superseded = entry.Running.Token;
                pull = next;
            }
        }
    }
}
