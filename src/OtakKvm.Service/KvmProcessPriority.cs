using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>What <see cref="KvmProcessPriority.Raise"/> did.</summary>
public enum ProcessPriorityOutcome
{
    /// <summary>The class was below <see cref="KvmProcessPriority.Wanted"/> and was raised.</summary>
    Raised,

    /// <summary>The class was already <see cref="KvmProcessPriority.Wanted"/> or higher and was left alone.</summary>
    Kept,

    /// <summary>The class could not be read or set; the process runs on at the class it has.</summary>
    Failed,
}

/// <summary>
/// The priority class of the process that runs the KVM: the installed
/// session agent, or the console in development (#64). The hooks, the
/// transports and the IPC all live there, and at the default Normal class a
/// program that keeps every CPU busy at Normal starves them: a low-level
/// hook callback waited 4 s for a time slice, Windows skipped the hook, and
/// the peer dropped the session. Raised to AboveNormal at start, every
/// thread of the process runs above every Normal-class thread.
/// </summary>
/// <remarks>
/// MWB asks for RealTime. Without SeIncreaseBasePriorityPrivilege, which
/// the agent token does not keep (#35), Windows gives High instead, and a
/// High process that misbehaves can starve the desktop; AboveNormal is the
/// smallest step above Normal. A class someone set higher by hand is kept.
/// </remarks>
public static class KvmProcessPriority
{
    /// <summary>The class the KVM process runs at, at least.</summary>
    public const ProcessPriorityClass Wanted = ProcessPriorityClass.AboveNormal;

    /// <summary>
    /// The class to set for a process that runs at <paramref name="current"/>:
    /// <see cref="Wanted"/> when <paramref name="current"/> is lower, or
    /// <see langword="null"/> to keep it (also for a value this does not know).
    /// </summary>
    public static ProcessPriorityClass? Target(ProcessPriorityClass current) =>
        Rank(current) < Rank(Wanted) ? Wanted : null;

    /// <summary>
    /// Raises <paramref name="process"/> to <see cref="Wanted"/> unless it
    /// runs at that class or higher, and logs 9010 with the class it ends up
    /// with. Never throws when the class cannot be read or set: the KVM still
    /// runs, only less well on a busy machine (Warning, <see cref="ProcessPriorityOutcome.Failed"/>).
    /// </summary>
    public static ProcessPriorityOutcome Raise(Process process, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(logger);

        ProcessPriorityClass before;
        try
        {
            before = process.PriorityClass;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(
                KvmLogEvents.ProcessPriority,
                ex,
                "Could not read the process priority class; it stays as it is ({Outcome}, the KVM wants at least {Wanted})",
                ProcessPriorityOutcome.Failed,
                Wanted);
            return ProcessPriorityOutcome.Failed;
        }

        if (Target(before) is not { } target)
        {
            Log(logger, before, before, ProcessPriorityOutcome.Kept);
            return ProcessPriorityOutcome.Kept;
        }

        try
        {
            process.PriorityClass = target;

            // The getter caches what the setter was given; read what Windows applied.
            process.Refresh();
            Log(logger, before, process.PriorityClass, ProcessPriorityOutcome.Raised);
            return ProcessPriorityOutcome.Raised;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(
                KvmLogEvents.ProcessPriority,
                ex,
                "Could not raise the process priority class from {Before} to {Wanted}; it stays where it was ({Outcome})",
                before,
                Wanted,
                ProcessPriorityOutcome.Failed);
            return ProcessPriorityOutcome.Failed;
        }
    }

    private static void Log(ILogger logger, ProcessPriorityClass before, ProcessPriorityClass now, ProcessPriorityOutcome outcome) =>
        logger.LogInformation(
            KvmLogEvents.ProcessPriority,
            "Process priority class is {PriorityClass} ({Outcome}; it was {Before}, the KVM wants at least {Wanted})",
            now,
            outcome,
            before,
            Wanted);

    private static int Rank(ProcessPriorityClass priorityClass) => priorityClass switch
    {
        ProcessPriorityClass.Idle => 0,
        ProcessPriorityClass.BelowNormal => 1,
        ProcessPriorityClass.Normal => 2,
        ProcessPriorityClass.AboveNormal => 3,
        ProcessPriorityClass.High => 4,
        ProcessPriorityClass.RealTime => 5,
        _ => int.MaxValue,
    };
}
